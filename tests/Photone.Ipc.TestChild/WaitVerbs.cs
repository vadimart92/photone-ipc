using System.Globalization;
using System.Runtime.CompilerServices;
using static Photone.Ipc.TestChild.Program;

namespace Photone.Ipc.TestChild;

/// <summary>Verbs that provoke faults which would end the test process itself: an access violation or a stack overflow in a wait.</summary>
internal static class WaitVerbs
{
    /// <summary>
    /// <c>dispose-race &lt;async|sync&gt; &lt;seconds&gt;</c>: again and again one thread waits on a reader that holds the last reference to its mapping while another
    /// thread disposes that reader, with more busy threads than cores, so either side is preempted at every point. A wait that touches the mapping after
    /// the disposal released it is an access violation, which ends this process. Prints "done iterations=N disposed=D".
    /// </summary>
    public static int DisposeRace(string[] args)
    {
        bool async = args[1] == "async";
        TimeSpan duration = TimeSpan.FromSeconds(double.Parse(args[2], CultureInfo.InvariantCulture));
        var options = new RingBufferOptions { PreFault = false };
        bool stop = false;
        for (int i = 0; i < Environment.ProcessorCount + 2; i++)
        {
            new Thread(() =>
            {
                while (!Volatile.Read(ref stop))
                {
                    Thread.SpinWait(100);
                }
            })
            { IsBackground = true }.Start();
        }

        RingReader<long>? shared = null;
        int round = 0;
        int disposedRounds = 0;
        var disposer = new Thread(() =>
        {
            int seen = 0;
            var rng = new Random(1);
            while (true)
            {
                int now;
                while ((now = Volatile.Read(ref round)) == seen)
                {
                    Thread.SpinWait(1);
                }

                if (now < 0)
                {
                    return;
                }

                seen = now;
                Thread.SpinWait(rng.Next(0, 60));
                shared!.Dispose();
                Volatile.Write(ref disposedRounds, now);
            }
        })
        { IsBackground = true, Priority = ThreadPriority.AboveNormal };
        disposer.Start();

        Print("racing");
        int iterations = 0;
        int refused = 0;
        long end = Environment.TickCount64 + (long)duration.TotalMilliseconds;
        while (Environment.TickCount64 < end)
        {
            RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12, null, options);
            RingReader<long> reader = buffer.CreateReader();
            buffer.Dispose();                                   // the reader holds the last reference: its Dispose unmaps
            shared = reader;
            iterations++;
            Volatile.Write(ref round, iterations);
            try
            {
                while (true)
                {
                    if (async)
                    {
                        ValueTask<bool> wait = reader.Wait(1);
                        _ = wait.IsCompleted ? wait.Result : wait.AsTask().GetAwaiter().GetResult();
                    }
                    else
                    {
                        reader.WaitSync(1);
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                refused++;
            }

            while (Volatile.Read(ref disposedRounds) != iterations)
            {
                Thread.SpinWait(1);
            }
        }

        Volatile.Write(ref round, -1);
        disposer.Join();
        Volatile.Write(ref stop, true);
        Print(Inv($"done iterations={iterations} disposed={refused}"));
        return 0;
    }

    /// <summary><c>deep-continuation &lt;depth&gt;</c>: recurses depth frames in the code after a suspended await, on the reader's waiter thread; prints "done depth=N thread=NAME".</summary>
    public static int DeepContinuation(string[] args)
    {
        int depth = int.Parse(args[1], CultureInfo.InvariantCulture);
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader = buffer.CreateReader();
        Task<string> consumer = Consume(reader, depth);         // suspends: nothing is written yet
        Thread.Sleep(50);
        using (Bucket<long> bucket = buffer.GetBucket(1))
        {
            bucket.Commit(1);
        }

        Print(consumer.GetAwaiter().GetResult());
        return 0;

        static async Task<string> Consume(RingReader<long> reader, int depth)
        {
            await reader.Wait(1).ConfigureAwait(false);
            string thread = Thread.CurrentThread.Name ?? "unnamed";
            return Inv($"done depth={Recurse(depth)} thread={thread}");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static int Recurse(int depth)
    {
        Span<long> frame = stackalloc long[16];                 // about what an ordinary method with a few locals and calls uses
        frame[depth & 15] = depth;
        return depth == 0 ? 0 : Recurse(depth - 1) + (frame[depth & 15] == depth ? 1 : 0);
    }
}
