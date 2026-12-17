namespace Recto.Pdf;

public enum WorkPriority
{
    /// <summary>Things the user is looking at right now.</summary>
    Visible = 0,
    /// <summary>Things that are likely to be needed soon (neighbouring pages, text).</summary>
    Normal = 1,
    /// <summary>Thumbnails, search, annotation scans.</summary>
    Background = 2,
    /// <summary>
    /// Polish such as sharper thumbnails: dequeued only when nothing else is queued, but like
    /// everything else it runs to completion once started, so more urgent work can wait on it.
    /// </summary>
    Idle = 3,
}

/// <summary>
/// PDFium is not thread safe, so every call into it is funnelled through one dedicated
/// thread. Work items are executed by priority and skipped when cancelled before they start.
/// </summary>
internal static class PdfWorker
{
    private abstract class WorkItem
    {
        public bool PostponeTrim { get; init; }
        public abstract void Execute();
    }

    private sealed class WorkItem<T>(Func<T> func, CancellationToken token) : WorkItem
    {
        public readonly TaskCompletionSource<T> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override void Execute()
        {
            if (token.IsCancellationRequested)
            {
                Completion.TrySetCanceled(token);
                return;
            }
            try
            {
                Completion.TrySetResult(func());
            }
            catch (OperationCanceledException oce)
            {
                Completion.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                Completion.TrySetException(ex);
            }
        }
    }

    private static readonly PriorityQueue<WorkItem, (int, long)> Queue = new();
    private static readonly object Gate = new();
    private static readonly List<Action> IdleCallbacks = [];
    // A heavy page holds tens of MB once parsed. Background work no longer pushes pages out of the cache, so this is
    // what lets them go: dropping them after a pause keeps memory below what eviction did, and a page is parsed again
    // no more often than when the sidebar's thumbnails evicted it.
    private const int IdleTrimMs = 1000;
    private static long _sequence;
    private static int _minPriority = int.MaxValue;

    static PdfWorker()
    {
        new Thread(Loop) { IsBackground = true, Name = "PDFium" }.Start();
    }

    public static Task<T> Run<T>(Func<T> func, WorkPriority priority = WorkPriority.Normal, CancellationToken token = default, bool postponeTrim = true)
    {
        var item = new WorkItem<T>(func, token) { PostponeTrim = postponeTrim };
        if (token.IsCancellationRequested)
        {
            item.Completion.TrySetCanceled(token);
            return item.Completion.Task;
        }
        lock (Gate)
        {
            Queue.Enqueue(item, ((int)priority, _sequence++));
            if ((int)priority < _minPriority) Volatile.Write(ref _minPriority, (int)priority);
            Monitor.Pulse(Gate);
        }
        return item.Completion.Task;
    }

    public static Task Run(Action action, WorkPriority priority = WorkPriority.Normal, CancellationToken token = default, bool postponeTrim = true)
        => Run(() => { action(); return true; }, priority, token, postponeTrim);

    /// <summary>Whether work more urgent than <paramref name="priority"/> is waiting, so a background batch can yield to it.</summary>
    public static bool HasHigherPriorityWork(WorkPriority priority) => Volatile.Read(ref _minPriority) < (int)priority;

    /// <summary>Registers a callback invoked on the worker thread once it has been idle for a short period. Call on the worker thread.</summary>
    public static void RegisterIdleTrim(Action callback) => IdleCallbacks.Add(callback);

    /// <summary>Removes a callback registered with <see cref="RegisterIdleTrim"/>. Call on the worker thread.</summary>
    public static void UnregisterIdleTrim(Action callback) => IdleCallbacks.Remove(callback);

    private static unsafe void Loop()
    {
        var config = new FPDF_LIBRARY_CONFIG { Version = 2 };
        Native.FPDF_InitLibraryWithConfig(&config);

        // A blinking form caret keeps waking the worker. Its ticks and redraws need
        // only the focused page, so they leave the deadline for other pages alone.
        long trimAt = 0;
        while (true)
        {
            WorkItem? item = null;
            bool runIdle = false;
            lock (Gate)
            {
                if (Queue.Count == 0 && trimAt != 0)
                {
                    int wait = (int)Math.Max(0, trimAt - Environment.TickCount64);
                    if (wait == 0 || !Monitor.Wait(Gate, wait) && Queue.Count == 0)
                    {
                        trimAt = 0;
                        runIdle = true;
                    }
                }
                if (!runIdle)
                {
                    while (Queue.Count == 0) Monitor.Wait(Gate);
                    item = Queue.Dequeue();
                    Volatile.Write(ref _minPriority, Queue.TryPeek(out _, out var next) ? next.Item1 : int.MaxValue);
                }
            }
            if (item is not null)
            {
                item.Execute();
                if (item.PostponeTrim) trimAt = Environment.TickCount64 + IdleTrimMs;
            }
            else if (runIdle)
            {
                for (int i = IdleCallbacks.Count - 1; i >= 0; i--) IdleCallbacks[i]();
            }
        }
    }
}
