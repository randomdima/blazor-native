using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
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
    /// once through <see cref="IResourcePort.FetchAsync"/> and kept, so the engine's synchronous readers (its sheets, its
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

        private sealed class Fetch
        {
            public Task<ResourceResponse> Task;
            public int Version;             // 0 until it ended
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

        /// <summary>Ends the fetches still on their way, which fail; later ones fail at once.</summary>
        public void Cancel() => _cancel.Cancel();

        private Task<ResourceResponse> Begin(string url, string documentLocation, string location, ResourceDestination destination)
        {
            Fetch fetch;
            lock (_lock)
            {
                if (_fetches.TryGetValue(location, out fetch))
                    return fetch.Task;
                fetch = new Fetch();
                _fetches.Add(location, fetch);
                _pending++;
                // Begun on the pool: the caller (a layout, a paint on the UI thread) goes on at once whatever the port does first.
                fetch.Task = Task.Run(() => _inner.FetchAsync(url, documentLocation, destination, _cancel.Token));
            }
            // Counted as ended once the task has: a reader woken by it finds the task completed.
            fetch.Task.ContinueWith(static (_, state) => ((Ended)state).Run(), new Ended(this, fetch), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return fetch.Task;
        }

        private sealed class Ended(FetchedResources owner, Fetch fetch)
        {
            public void Run()
            {
                TaskCompletionSource settled = null;
                lock (owner._lock)
                {
                    fetch.Version = Interlocked.Increment(ref owner._arrivals);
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
