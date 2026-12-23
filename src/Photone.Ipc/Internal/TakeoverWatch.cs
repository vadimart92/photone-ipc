namespace Photone.Ipc.Internal;

/// <summary>A reader with a deferred request, as <see cref="TakeoverWatch"/> sees it.</summary>
internal interface ITakeoverWatched
{
    /// <summary>Called every <see cref="TakeoverWatch.IntervalMs"/> on the watch thread. <see langword="false"/>: stop watching (<see cref="TakeoverWatch.Add"/> starts again).</summary>
    bool OnTakeoverTick();
}

/// <summary>
/// One background thread per process that looks after readers whose waiter thread is running the caller's code with a wait pending (DESIGN §14.3). It exists
/// only while there are such readers (plus an idle time) and holds a reader only that long. Not a <see cref="Timer"/>: each tick of one wakes a thread-pool
/// worker, which then spins for more work, and a mostly blocked reader paid 5% of a core for that.
/// </summary>
internal static class TakeoverWatch
{
    /// <summary>Windows rounds it up to its 15.6 ms tick, so a request is noticed after one to two ticks.</summary>
    internal const int IntervalMs = 15;

    private const int IdleExitMs = 5_000;

    private static readonly object s_gate = new();
    private static List<ITakeoverWatched> s_watched = [];
    private static bool s_running;

    /// <summary>Starts watching <paramref name="reader"/>, which must not be watched already.</summary>
    internal static void Add(ITakeoverWatched reader)
    {
        lock (s_gate)
        {
            s_watched.Add(reader);
            if (s_running)
            {
                Monitor.Pulse(s_gate);
                return;
            }

            try
            {
                new Thread(Run, 256 * 1024) { IsBackground = true, Name = "photone-watch" }.UnsafeStart();
                s_running = true;
            }
            catch
            {
                s_watched.Remove(reader);
                throw;
            }
        }
    }

    private static void Run()
    {
        var current = new List<ITakeoverWatched>();
        while (true)
        {
            lock (s_gate)
            {
                while (s_watched.Count == 0)
                {
                    if (!Monitor.Wait(s_gate, IdleExitMs) && s_watched.Count == 0)
                    {
                        s_running = false;
                        return;
                    }
                }
            }

            Thread.Sleep(IntervalMs);
            lock (s_gate)
            {
                (current, s_watched) = (s_watched, current);        // s_watched is empty now: readers added from here on wait for the next tick
            }

            for (int i = current.Count - 1; i >= 0; i--)
            {
                if (!current[i].OnTakeoverTick())
                {
                    current.RemoveAt(i);
                }
            }

            lock (s_gate)
            {
                s_watched.AddRange(current);
            }

            current.Clear();
        }
    }
}
