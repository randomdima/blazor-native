using Microsoft.AspNetCore.Components;

namespace BlazorNative.Components;

/// <summary>
/// Razor's dispatcher on the UI thread (Components-Plan.md §4.1): work from the UI thread runs at once; work from any other
/// thread (an async handler's continuation) waits in a queue that <see cref="Drain"/> runs on the UI thread, before a frame.
/// </summary>
/// <remarks>
/// While the dispatcher runs components' work (<see cref="Enter"/>, and the work <c>InvokeAsync</c> runs at once), its
/// synchronization context is current, so an await in a handler or lifecycle method continues through the queue on the UI
/// thread, as Blazor's own dispatcher arranges. An
/// exception out of queued work (an <c>async void</c> handler's continuation) is reported through
/// <see cref="Microsoft.AspNetCore.Components.RenderTree.Renderer.UnhandledSynchronizationException"/>, and the queue goes on.
/// </remarks>
public sealed class UiDispatcher : Dispatcher
{
    private readonly Thread _thread = Thread.CurrentThread;
    private readonly Queue<Action> _queue = new Queue<Action>();
    private readonly SynchronizationContext _context;

    public UiDispatcher() => _context = new QueueContext(this);

    private sealed class QueueContext(UiDispatcher dispatcher) : SynchronizationContext
    {
        public override void Post(SendOrPostCallback callback, object state) => dispatcher.Enqueue(() => callback(state));

        public override void Send(SendOrPostCallback callback, object state)
        {
            if (dispatcher.CheckAccess())
                callback(state);
            else
                dispatcher.InvokeAsync(() => callback(state)).Wait();
        }

        public override SynchronizationContext CreateCopy() => this;
    }

    /// <summary>Makes the dispatcher's synchronization context current until the returned scope is disposed.</summary>
    public Scope Enter()
    {
        SynchronizationContext previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(_context);
        return new Scope(previous);
    }

    public readonly struct Scope(SynchronizationContext previous) : IDisposable
    {
        public void Dispose() => SynchronizationContext.SetSynchronizationContext(previous);
    }

    public override bool CheckAccess() => Thread.CurrentThread == _thread;

    /// <summary>
    /// Runs what was queued before the call; on the UI thread. Work queued while it runs (a continuation of the work, a
    /// task its page's event loop posts again) waits for the next drain, so a chain of posts cannot keep the host from
    /// drawing: the queuing woke the host (<see cref="Queued"/>), whose next pass comes at once.
    /// </summary>
    public void Drain()
    {
        int count;
        lock (_queue)
            count = _queue.Count;
        using Scope scope = Enter();
        for (; count > 0; count--)
        {
            Action work;
            lock (_queue)
            {
                if (_queue.Count == 0)
                    return;
                work = _queue.Dequeue();
            }
            try
            {
                work();
            }
            catch (Exception e)
            {
                Report(e);
            }
        }
    }

    /// <summary>Reports an exception out of the components' work, which the UI thread survives.</summary>
    internal void Report(Exception exception) => OnUnhandledException(new UnhandledExceptionEventArgs(exception, isTerminating: false));

    public override Task InvokeAsync(Action workItem)
    {
        if (CheckAccess())
        {
            using (Enter())
                workItem();
            return Task.CompletedTask;
        }
        var done = new TaskCompletionSource();
        Enqueue(() =>
        {
            try
            {
                workItem();
                done.SetResult();
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }

    public override Task InvokeAsync(Func<Task> workItem)
    {
        if (CheckAccess())
        {
            using (Enter())
                return workItem();
        }
        var done = new TaskCompletionSource();
        Enqueue(() => Started(workItem).ContinueWith(t => Complete(t, done), TaskScheduler.Default));
        return done.Task;
    }

    public override Task<TResult> InvokeAsync<TResult>(Func<TResult> workItem)
    {
        if (CheckAccess())
        {
            using (Enter())
                return Task.FromResult(workItem());
        }
        var done = new TaskCompletionSource<TResult>();
        Enqueue(() =>
        {
            try
            {
                done.SetResult(workItem());
            }
            catch (Exception e)
            {
                done.SetException(e);
            }
        });
        return done.Task;
    }

    public override Task<TResult> InvokeAsync<TResult>(Func<Task<TResult>> workItem)
    {
        if (CheckAccess())
        {
            using (Enter())
                return workItem();
        }
        var done = new TaskCompletionSource<TResult>();
        Enqueue(() => Started(workItem).ContinueWith(t =>
        {
            if (t.IsFaulted)
                done.SetException(t.Exception!.InnerExceptions);
            else if (t.IsCanceled)
                done.SetCanceled();
            else
                done.SetResult(t.Result);
        }, TaskScheduler.Default));
        return done.Task;
    }

    /// <summary>
    /// Called on the queuing thread after work was queued, so the UI thread's wait ends (Mirror-Plan.md N6): a window's
    /// platform, a view's channel. Set before work can be queued; it must not block.
    /// </summary>
    public Action Queued { get; set; }

    /// <summary>Queues <paramref name="work"/> for the next <see cref="Drain"/>, from any thread, the UI thread's own included.</summary>
    internal void Post(Action work) => Enqueue(work);

    private void Enqueue(Action work)
    {
        lock (_queue)
            _queue.Enqueue(work);
        Queued?.Invoke();
    }

    /// <summary>The task <paramref name="workItem"/> returns; a faulted one if it throws before it has one, so the caller's task faults, not the queue.</summary>
    private static Task Started(Func<Task> workItem)
    {
        try
        {
            return workItem();
        }
        catch (Exception e)
        {
            return Task.FromException(e);
        }
    }

    private static Task<TResult> Started<TResult>(Func<Task<TResult>> workItem)
    {
        try
        {
            return workItem();
        }
        catch (Exception e)
        {
            return Task.FromException<TResult>(e);
        }
    }

    private static void Complete(Task task, TaskCompletionSource done)
    {
        if (task.IsFaulted)
            done.SetException(task.Exception!.InnerExceptions);
        else if (task.IsCanceled)
            done.SetCanceled();
        else
            done.SetResult();
    }
}
