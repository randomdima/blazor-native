using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BlazorNative.Css;
using BlazorNative.Images;

namespace BlazorNative.Images
{
    /// <summary>What the engine fetches a resource for (Browser-Requirements.md WR14): a port may order its requests by it.</summary>
    public enum ResourceDestination : byte
    {
        Document,
        Style,
        Font,
        Image,
        Frame,
    }

    /// <summary>
    /// A resource an <see cref="IResourcePort.FetchAsync"/> gave (Browser-Requirements.md WR11): where it came from after
    /// redirects, its status, its media type and charset as the response named them (null where it named none), its bytes.
    /// </summary>
    public sealed class ResourceResponse(string location, byte[] body)
    {
        public string Location { get; } = location;

        public byte[] Body { get; } = body ?? throw new ArgumentNullException(nameof(body));

        /// <summary>200 for a resource with no status of its own (a file).</summary>
        public int Status { get; init; } = 200;

        public string ContentType { get; init; }

        public string Charset { get; init; }
    }

    /// <summary>
    /// A synchronous <see cref="IResourcePort.Load"/> of a resource still on its way (<see cref="FetchedResources"/>): the
    /// fetch has begun, and the port's <see cref="IResourcePort.Version"/> grows when it arrives.
    /// </summary>
    public sealed class ResourcePendingException(string location) : IOException($"{location}: still loading")
    {
        public string Location { get; } = location;
    }
}

namespace BlazorNative
{
    /// <summary>
    /// One document's resources over an asynchronous port (Browser-Requirements.md WR11, WR12): each location fetched
    /// once through <see cref="IResourcePort.FetchAsync"/> and kept (an image's until <see cref="Forget"/>, a sheet's until
    /// it is parsed, <see cref="DropSheet"/>), so the engine's synchronous readers (its sheets, its
    /// fonts) take what arrived and never wait: a <see cref="Load"/> of what has not arrived begins its fetch and throws
    /// <see cref="ResourcePendingException"/>, and its arrival is a new <see cref="Version"/>, which the document's sheets
    /// follow (<see cref="DocumentSheets"/>) and <see cref="Arrived"/> tells the host.
    /// </summary>
    /// <remarks>
    /// Thread-safe: fetches complete on the thread pool. <see cref="Cancel"/> ends what is still on its way, when the
    /// document is no longer shown (WR14).
    /// </remarks>
    public sealed class FetchedResources : IResourcePort
    {
        private readonly IResourcePort _inner;
        private readonly object _lock = new object();
        private readonly Dictionary<string, Fetch> _fetches = new Dictionary<string, Fetch>(StringComparer.Ordinal);
        private readonly CancellationTokenSource _cancel = new CancellationTokenSource();
        private TaskCompletionSource _settled;
        private int _pending, _arrivals;
        private readonly Dictionary<string, PreparedSheet> _sheets = new Dictionary<string, PreparedSheet>(StringComparer.Ordinal);

        /// <summary>A sheet parsed ahead (<see cref="PrepareSheet"/>): its fetch, and its parse once that arrived, with what the parse reported.</summary>
        private sealed class PreparedSheet(Task<ResourceResponse> fetch)
        {
            public readonly Task<ResourceResponse> Fetch = fetch;
            public readonly Diagnostics Diagnostics = new Diagnostics();
            public Task<CssStyleSheet> Parse;
        }

        private sealed class Fetch
        {
            public Task<ResourceResponse> Task;
            public int Version;             // 0 until it ended
            public ResourceDestination Destination;
            public bool Dropped;            // a parsed sheet's bytes are gone: read again, it is fetched again
            public WeakReference<CssStyleSheet> Parsed;
        }

        public FetchedResources(IResourcePort inner) => _inner = inner ?? throw new ArgumentNullException(nameof(inner));

        /// <summary>The port fetched through.</summary>
        public IResourcePort Inner => _inner;

        /// <summary>Called on the thread pool each time a fetch ends, arrived or failed: the host draws again soon.</summary>
        public Action Arrived { get; set; }

        /// <summary>Fetches begun and not yet ended.</summary>
        public int Pending => Volatile.Read(ref _pending);

        /// <summary>The locations fetched or being fetched.</summary>
        public IReadOnlyCollection<string> Locations
        {
            get
            {
                lock (_lock)
                    return [.. _fetches.Keys];
            }
        }

        public bool Asynchronous => true;

        public string Locate(string url, string documentLocation) => _inner.Locate(url, documentLocation);

        public int Version => _inner.Version + Volatile.Read(ref _arrivals);

        public int VersionOf(string location)
        {
            lock (_lock)
            {
                if (_fetches.TryGetValue(location, out Fetch fetch))
                    return fetch.Version;
            }
            return _inner.VersionOf(location);
        }

        public byte[] Load(string url, string documentLocation)
        {
            if (DataUrl.Is(url))
                return DataUrl.Decode(url, out _);
            string location = Locate(url, documentLocation);
            Task<ResourceResponse> task = Begin(url, documentLocation, location, ResourceDestination.Style);  // sheets and fonts read this way
            if (!task.IsCompleted)
                throw new ResourcePendingException(location);
            return task.IsCompletedSuccessfully ? task.Result.Body : throw Failure(location, task);
        }

        public Task<ResourceResponse> FetchAsync(string url, string documentLocation, ResourceDestination destination, CancellationToken cancellation)
        {
            if (DataUrl.Is(url))
                return Task.FromResult(new ResourceResponse(url, DataUrl.Decode(url, out _)));
            Task<ResourceResponse> task = Begin(url, documentLocation, Locate(url, documentLocation), destination);
            return cancellation.CanBeCanceled ? task.WaitAsync(cancellation) : task;
        }

        /// <summary>Lets go of an image's response; a sheet's or a font's, read again by the document's sheets, stays.</summary>
        public void Forget(string url, string documentLocation)
        {
            string location = Locate(url, documentLocation);
            lock (_lock)
            {
                if (_fetches.TryGetValue(location, out Fetch fetch) && fetch.Destination == ResourceDestination.Image && fetch.Task is { IsCompletedSuccessfully: true })
                    _fetches.Remove(location);
            }
        }

        /// <summary>
        /// Lets go of a style sheet's bytes once <paramref name="sheet"/> is parsed from them (Memory-Plan.md ME16). While that
        /// sheet lives, another reader takes it (<see cref="TryGetParsed"/>); after it, a read fetches the location again, as
        /// a new one, and <see cref="VersionOf"/> stays what it was: its content did not change.
        /// </summary>
        internal void DropSheet(string location, CssStyleSheet sheet)
        {
            lock (_lock)
            {
                if (!_fetches.TryGetValue(location, out Fetch fetch) || fetch.Dropped || fetch.Destination != ResourceDestination.Style || !fetch.Task.IsCompletedSuccessfully)
                    return;
                fetch.Task = null;
                (fetch.Dropped, fetch.Parsed) = (true, new WeakReference<CssStyleSheet>(sheet));
            }
        }

        /// <summary>The sheet parsed from the bytes dropped at <paramref name="location"/>, while something still holds it; not one of another document's atoms.</summary>
        internal bool TryGetParsed(string location, AtomTable atoms, out CssStyleSheet sheet)
        {
            sheet = null;
            lock (_lock)
                return _fetches.TryGetValue(location, out Fetch fetch) && fetch.Dropped && fetch.Parsed.TryGetTarget(out sheet) && sheet.Atoms == atoms;
        }

        /// <summary>Completes once no fetch is on its way (at once when none is); a fetch begun meanwhile is waited for too.</summary>
        public Task WhenSettled()
        {
            lock (_lock)
            {
                if (_pending == 0)
                    return Task.CompletedTask;
                return (_settled ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
            }
        }

        /// <summary>
        /// Begins reading the sheet a document's <c>link</c> names, before its sheets are read (<see cref="DocumentSheets"/>):
        /// fetched, then parsed on the thread pool into <paramref name="atoms"/> as soon as it arrives. The document's sheets take the parsed sheet when they read the link, waiting for a parse
        /// still running but never for the network (<see cref="TakeSheet"/>). A location prepared already is not again.
        /// </summary>
        /// <remarks>
        /// Called on the thread that uses <paramref name="atoms"/>, which is shared until the parse ends
        /// (<see cref="AtomTable.BeginShared"/>). A browser parses a sheet its parser meets while the page's scripts run; a
        /// large one (YouTube's is 3.9 MB) then costs nothing on the way to the first view.
        /// </remarks>
        public void PrepareSheet(string href, string documentLocation, AtomTable atoms)
        {
            if (DataUrl.Is(href))
                return;
            string location = Locate(href, documentLocation);
            PreparedSheet sheet;
            lock (_lock)
            {
                if (_sheets.ContainsKey(location))
                    return;
                _sheets.Add(location, sheet = new PreparedSheet(Begin(href, documentLocation, location, ResourceDestination.Style)));
            }
            atoms.BeginShared();
            sheet.Parse = ParseAsync(sheet, location, atoms);
        }

        private async Task<CssStyleSheet> ParseAsync(PreparedSheet prepared, string location, AtomTable atoms)
        {
            try
            {
                ResourceResponse response = await prepared.Fetch.ConfigureAwait(false);
                await Task.Yield();             // off the fetch's continuation
                CssStyleSheet sheet = CssStyleSheet.Parse(DocumentLoader.Decode(response.Body), System.IO.Path.GetFileName(location), CssOrigin.Author, atoms, prepared.Diagnostics, location);
                return sheet;
            }
            catch (Exception)
            {
                return null;                    // read as any sheet is, which reports what failed
            }
            finally
            {
                atoms.EndShared();
            }
        }

        /// <summary>
        /// The sheet <see cref="PrepareSheet"/> parsed at <paramref name="location"/>, once, its diagnostics added to
        /// <paramref name="diagnostics"/>; false while its bytes are on their way, or when it was not prepared or failed. A parse
        /// still running is waited for.
        /// </summary>
        internal bool TakeSheet(string location, Diagnostics diagnostics, out CssStyleSheet sheet)
        {
            sheet = null;
            PreparedSheet prepared;
            lock (_lock)
            {
                if (!_sheets.TryGetValue(location, out prepared) || prepared?.Parse == null || !prepared.Fetch.IsCompleted)
                    return false;
                _sheets[location] = null;       // taken: a second link to it parses its own
            }
            if ((sheet = prepared.Parse.GetAwaiter().GetResult()) == null)
                return false;
            diagnostics.AddRange(prepared.Diagnostics);
            return true;
        }

        /// <summary>Ends the fetches still on their way, which fail; later ones fail at once.</summary>
        public void Cancel() => _cancel.Cancel();

        private Task<ResourceResponse> Begin(string url, string documentLocation, string location, ResourceDestination destination)
        {
            Fetch fetch;
            Task<ResourceResponse> task;
            lock (_lock)
            {
                if (_fetches.TryGetValue(location, out fetch))
                {
                    if (!fetch.Dropped)
                        return fetch.Task;
                    (fetch.Dropped, fetch.Parsed) = (false, null);
                }
                else
                    _fetches.Add(location, fetch = new Fetch { Destination = destination });
                _pending++;
                // Begun on the pool: the caller (a layout, a paint on the UI thread) goes on at once whatever the port does first.
                fetch.Task = task = Task.Run(() => _inner.FetchAsync(url, documentLocation, destination, _cancel.Token));
            }
            // Counted as ended once the task has: a reader woken by it finds the task completed.
            task.ContinueWith(static (_, state) => ((Ended)state).Run(), new Ended(this, fetch), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return task;
        }

        private sealed class Ended(FetchedResources owner, Fetch fetch)
        {
            public void Run()
            {
                TaskCompletionSource settled = null;
                lock (owner._lock)
                {
                    int arrival = Interlocked.Increment(ref owner._arrivals);
                    if (fetch.Version == 0)
                        fetch.Version = arrival;
                    if (--owner._pending == 0)
                        (settled, owner._settled) = (owner._settled, null);
                }
                settled?.TrySetResult();
                owner.Arrived?.Invoke();
            }
        }

        private static IOException Failure(string location, Task task)
        {
            Exception inner = task.Exception?.InnerException;
            return inner is IOException io ? io
                : new IOException(task.IsCanceled ? $"{location}: cancelled" : $"{location}: {inner?.Message}", inner);
        }
    }
}
