using System.Collections.Concurrent;

namespace Makomatic.Internal;

/// <summary>
/// The threads that send accessibility requests ahead of the code that needs their answers. A request is a blocking
/// round trip to the app, so several in flight at once keep the app answering instead of waiting on this process
/// between each one.
/// </summary>
internal static class Pool
{
    private static readonly ConcurrentStack<Action> Work = new();
    private static readonly SemaphoreSlim Ready = new(0);
    private static int started;

    /// <summary>How many threads send requests; <c>MAKOMATIC_THREADS</c> overrides it, and 0 turns read-ahead off.</summary>
    public static readonly int Threads = int.TryParse(Environment.GetEnvironmentVariable("MAKOMATIC_THREADS"), out var asked)
        ? Math.Clamp(asked, 0, 64)
        : Math.Clamp(Environment.ProcessorCount, 2, 8);

    public static bool Enabled => Threads > 0;

    private static void EnsureStarted()
    {
        if (Volatile.Read(ref started) != 0 || Interlocked.Exchange(ref started, 1) != 0) return;
        for (var index = 0; index < Threads; index++)
        {
            new Thread(Loop) { IsBackground = true, Name = $"makomatic-{index}" }.Start();
        }
    }

    private static void Loop()
    {
        while (true)
        {
            Ready.Wait();
            RunOne();
        }
    }

    /// <summary>Runs one queued piece of work on this thread, for a thread that waits on work it queued; false when none is queued.</summary>
    public static bool RunOne()
    {
        if (!Work.TryPop(out var work)) return false;
        var pool = ObjC.objc_autoreleasePoolPush();
        try
        {
            work();
        }
        catch
        {
            // Read-ahead only warms answers: the code that needs one reads it again and reports the failure itself.
        }
        finally
        {
            ObjC.objc_autoreleasePoolPop(pool);
        }

        return true;
    }

    /// <summary>Queues work for a pool thread; the newest work runs first. Runs it here when read-ahead is off.</summary>
    public static void Push(Action work)
    {
        if (!Enabled)
        {
            work();
            return;
        }

        EnsureStarted();
        Work.Push(work);
        Ready.Release();
    }

    /// <summary>Starts a read on a pool thread; <see cref="Pending{T}.Result"/> waits for it, or runs it if no thread took it yet.</summary>
    public static Pending<T> Start<T>(Func<T> read)
    {
        var pending = new Pending<T>(read);
        if (Enabled) Push(pending.Run);
        return pending;
    }

    /// <summary>A read that may be running on a pool thread.</summary>
    internal sealed class Pending<T>(Func<T> read)
    {
        private readonly object gate = new();
        private volatile bool done;
        private T? value;
        private Exception? error;

        public void Run()
        {
            if (done) return;
            lock (gate)
            {
                if (done) return;
                try
                {
                    value = read();
                }
                catch (Exception thrown)
                {
                    error = thrown;
                }

                done = true;
            }
        }

        /// <summary>The read's answer; throws what the read threw.</summary>
        public T Result
        {
            get
            {
                Run();
                return error is null ? value! : throw error;
            }
        }
    }
}

/// <summary>An answer read at most once, by whichever thread asks first; the others wait for it.</summary>
internal sealed class Once<T>
{
    private volatile bool done;
    private T value = default!;

    public bool Done => done;

    public T Get<TState>(TState state, Func<TState, T> read)
    {
        if (done) return value;
        lock (this)
        {
            if (!done)
            {
                value = read(state);
                done = true;
            }
        }

        return value;
    }
}
