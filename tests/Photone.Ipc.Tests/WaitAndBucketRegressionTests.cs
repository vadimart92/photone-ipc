using System.Diagnostics;
using System.Reflection;
using Photone.Ipc.Internal;

namespace Photone.Ipc.Tests;

/// <summary>Regression tests for the defects found in the review of December 2026 (docs/REVIEW-NOTES.md, W1-W8).</summary>
[Collection("ipc")]   // blocking, timing-sensitive, and some spawn a child process
public sealed class WaitAndBucketRegressionTests
{
    private static readonly TimeSpan s_hang = TimeSpan.FromSeconds(10);

    // ------------------------------------------------------------------ W1: Dispose racing the start of a wait

    [Theory]
    [InlineData("async")]
    [InlineData("sync")]
    public void ReaderDispose_RacingTheStartOfAWait_NeverTouchesTheReleasedMapping(string kind)
    {
        using ChildProcess child = ChildProcess.Start("dispose-race", kind, "6");
        Assert.Equal("racing", child.ReadLine(RingTestUtil.Long));
        Assert.StartsWith("done ", child.ReadLine(RingTestUtil.Long));      // an access violation closes stdout instead
        Assert.Equal(0, child.WaitForExit(RingTestUtil.Short));
    }

    // ------------------------------------------------------------------ W2: Wait on the reader's own waiter thread

    /// <summary>Suspends one wait and completes it from another thread, so the caller continues on the reader's waiter thread.</summary>
    private static async Task HopAsync(RingBuffer<long> buffer, RingReader<long> reader)
    {
        ValueTask<bool> wait = reader.Wait(1);
        Assert.False(wait.IsCompleted);
        Task writer = Task.Run(() =>
        {
            RingTestUtil.WaitUntil(() => RingTestUtil.ReaderBitSet(buffer, reader.Slot), "reader bit set");
            Thread.Sleep(30);
            RingTestUtil.WriteSequence(buffer, 1, 1);
        });
        Assert.True(await wait.ConfigureAwait(false));
        writer.Wait(RingTestUtil.Long);
        reader.Advance(1);
        AssertOnWaiterThread();
    }

    private static void AssertOnWaiterThread() => Assert.StartsWith("photone-wait-r", Thread.CurrentThread.Name);

    [Fact]
    public async Task WaitOnTheWaiterThread_IsPending_AndCancellableByTheCaller()
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader = buffer.CreateReader();
        await Task.Run(async () =>
        {
            await HopAsync(buffer, reader).ConfigureAwait(false);
            using var cts = new CancellationTokenSource();
            ValueTask<bool> wait = reader.Wait(1, cts.Token);              // used to block right here, before the caller could cancel
            Assert.False(wait.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () => await wait.ConfigureAwait(false)).ConfigureAwait(false);
            RingTestUtil.WriteSequence(buffer, 1, 1);
            Assert.True(await reader.Wait(1).ConfigureAwait(false));       // still usable
        }).WaitAsync(s_hang);
    }

    [Fact]
    public async Task WaitOnTheWaiterThread_InWhenAny_NoticesTheOtherBuffer()
    {
        using RingBuffer<long> buffer1 = RingBuffer<long>.Create(1 << 12);
        using RingBuffer<long> buffer2 = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader1 = buffer1.CreateReader();
        using RingReader<long> reader2 = buffer2.CreateReader();
        await Task.Run(async () =>
        {
            Task<bool> second = reader2.Wait(1).AsTask();
            await HopAsync(buffer1, reader1).ConfigureAwait(false);
            Task<bool> first = reader1.Wait(1).AsTask();                   // nothing will ever arrive in buffer1
            Task any = Task.WhenAny(first, second);
            RingTestUtil.WriteSequence(buffer2, 1, 1);
            await any.ConfigureAwait(false);
            Assert.True(second.IsCompleted);
            Assert.False(first.IsCompleted);
            RingTestUtil.WriteSequence(buffer1, 1, 1);
            Assert.True(await first.ConfigureAwait(false));
        }).WaitAsync(s_hang);
    }

    public enum Blocking
    {
        /// <summary><c>GetAwaiter().GetResult()</c> on the value task itself.</summary>
        ValueTask,

        /// <summary>Blocking on the task made from it.</summary>
        AsTask,

        /// <summary>Blocking on an async method that awaits the wait.</summary>
        AsyncMethod,
    }

    [Theory]
    [InlineData(Blocking.ValueTask)]
    [InlineData(Blocking.AsTask)]
    [InlineData(Blocking.AsyncMethod)]
    public async Task WaitOnTheWaiterThread_SyncOverAsync_DoesNotDeadlock(Blocking blocking)
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader = buffer.CreateReader();
        await Task.Run(async () =>
        {
            await HopAsync(buffer, reader).ConfigureAwait(false);
            for (int i = 0; i < 5; i++)
            {
                Task writer = Task.Run(() =>
                {
                    Thread.Sleep(20);
                    RingTestUtil.WriteSequence(buffer, 1, 1);
                });
                Assert.True(blocking switch
                {
                    Blocking.ValueTask => Block(reader.Wait(1), i),
                    Blocking.AsTask => reader.Wait(1).AsTask().GetAwaiter().GetResult(),
                    _ => Nested(reader).GetAwaiter().GetResult(),
                });
                reader.Advance(1);
                writer.Wait(RingTestUtil.Long);
            }

            // and the reader still works asynchronously from here
            Task last = Task.Run(() =>
            {
                Thread.Sleep(20);
                RingTestUtil.WriteSequence(buffer, 1, 1);
            });
            Assert.True(await reader.Wait(1).ConfigureAwait(false));
            reader.Advance(1);
            await last.ConfigureAwait(false);
        }).WaitAsync(s_hang);

        static bool Block(ValueTask<bool> wait, int i)
        {
            if (i == 2)
            {
                Thread.Sleep(80);                                          // the loop moves to another thread between the wait and the read of its result
            }

            return wait.GetAwaiter().GetResult();
        }

        static async Task<bool> Nested(RingReader<long> reader) => await reader.Wait(1).ConfigureAwait(false);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WaitOnTheWaiterThread_ThenDispose_CompletesWithObjectDisposed(bool fromAnotherThread)
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        RingReader<long> reader = buffer.CreateReader();
        await Task.Run(async () =>
        {
            await HopAsync(buffer, reader).ConfigureAwait(false);
            Task<bool> wait = reader.Wait(1).AsTask();
            if (fromAnotherThread)
            {
                Task.Run(reader.Dispose).Wait(RingTestUtil.Long);          // while this thread, the waiter thread, is blocked in user code
            }
            else
            {
                reader.Dispose();
            }

            await Assert.ThrowsAsync<ObjectDisposedException>(() => wait).ConfigureAwait(false);
        }).WaitAsync(s_hang);
        Assert.Equal(0, buffer.ActiveReaderCount);
    }

    [Fact]
    public async Task WaitOnTheWaiterThread_LongSynchronousWorkAfterIt_LosesNothing()
    {
        // The waiter thread is busy for much longer than the takeover delay between Wait and await, again and again, under load.
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader = buffer.CreateReader();
        const int Messages = 3_000;
        await Task.Run(async () =>
        {
            Task writer = Task.Run(() =>
            {
                for (int i = 0; i < Messages; i++)
                {
                    RingTestUtil.WriteSequence(buffer, 1, 1);
                    Thread.SpinWait(i % 7 * 400);
                }
            });
            for (int i = 0; i < Messages; i++)
            {
                ValueTask<bool> wait = reader.Wait(1);
                if (i % 100 == 0)
                {
                    Thread.Sleep(i % 300 == 0 ? 60 : 15);                  // well past, and right around, the takeover delay
                }

                Assert.True(await wait.ConfigureAwait(false));
                Assert.True(reader.TryRead(1, out Chunk<long> chunk));
                RingTestUtil.VerifyChunk(chunk);
                reader.Advance(1);
            }

            await writer.ConfigureAwait(false);
        }).WaitAsync(RingTestUtil.Long);
        Assert.Equal(Messages, reader.ReadCursor);
    }

    // ------------------------------------------------------------------ W3: spinning forever still notices a dead peer

    public static TheoryData<TimeSpan, TimeSpan?> EndlessSpins => new()
    {
        { Timeout.InfiniteTimeSpan, null },
        { TimeSpan.FromHours(1), null },
        { TimeSpan.FromMicroseconds(20), Timeout.InfiniteTimeSpan },
    };

    [Theory]
    [MemberData(nameof(EndlessSpins))]
    public void SpinningWriter_EvictsAKilledReader(TimeSpan spin, TimeSpan? maxSpin)
    {
        string name = $"photone-test-{Environment.ProcessId}-{Guid.NewGuid():N}";
        RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12, name, new RingBufferOptions { SpinTime = spin, MaxSpinTime = maxSpin });
        try
        {
            using ChildProcess child = ChildProcess.Start("crash-reader", name);
            Assert.StartsWith("ready ", child.ReadLine(RingTestUtil.Long));
            int c = (int)buffer.Capacity;
            RingTestUtil.WriteSequence(buffer, c, c);
            Task write = Task.Run(() => RingTestUtil.WriteSequence(buffer, 1, 1));
            Thread.Sleep(100);
            Assert.False(write.IsCompleted);
            child.Kill();
            child.WaitForExit(RingTestUtil.Short);
            Assert.True(write.Wait(RingTestUtil.Short), "the writer still waits for a reader whose process is gone");
            Assert.Equal(1, buffer.EvictedReaders);
        }
        finally
        {
            buffer.Dispose();
        }
    }

    [Fact]
    public void SpinningReader_WithoutAProcessHandle_NoticesAKilledWriter()
    {
        string name = $"photone-test-{Environment.ProcessId}-{Guid.NewGuid():N}";
        using ChildProcess child = ChildProcess.Start("writer", name, "1");
        Assert.StartsWith("ready ", child.ReadLine(RingTestUtil.Long));
        using RingBuffer<long> buffer = RingBuffer<long>.Open(name);
        using RingReader<long> reader = buffer.CreateReader(new ReaderOptions { SpinTime = Timeout.InfiniteTimeSpan });

        // what ResolveWriterProcess leaves behind when the writer's process may not be opened (ERROR_ACCESS_DENIED): poll mode
        typeof(RingReader<long>).GetField("_writerProc", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(reader, (nint)0);
        Task<bool> wait = Task.Run(() => reader.WaitSync(1));
        Thread.Sleep(100);
        Assert.False(wait.IsCompleted);
        child.Kill();
        Assert.True(wait.Wait(RingTestUtil.Short), "the reader still spins although the writer's process is gone");
        Assert.False(wait.Result);
        Assert.Equal(ReaderStatus.WriterTerminated, reader.Status);
    }

    // ------------------------------------------------------------------ W4: stale copies of a bucket

    [Fact]
    public void StaleBucketCopy_CannotCommitTheNextBucket()
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 13);
        using RingReader<long> reader = buffer.CreateReader();
        int c = (int)buffer.Capacity;
        Bucket<long> first = buffer.GetBucket(c);
        Bucket<long> copy = first;
        first.Commit(c / 2);
        Bucket<long> second = buffer.GetBucket(10);
        Assert.IsType<InvalidOperationException>(CommitError(ref copy, c));
        Assert.Equal(c / 2, reader.Available);
        second.Commit(10);                                                 // untouched by the stale commit
        Assert.Equal(c / 2 + 10, reader.Available);
    }

    [Theory]
    [InlineData(TagMode.None)]
    [InlineData(TagMode.InProcess)]
    [InlineData(TagMode.CrossProcess)]
    public void StaleBucketCopy_AfterAnEmptyCommit_HasTheSameCursor_AndIsStillRefused(TagMode mode)
    {
        var options = new RingBufferOptions { Tags = mode, TagSerializer = new JsonTagSerializer() };
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 13, options: options);
        using RingReader<long> reader = buffer.CreateReader();
        Bucket<long> first = buffer.GetBucket(4);
        Bucket<long> commits = first;
        Bucket<long> commitsNothing = first;
        Bucket<long> disposes = first;
        Bucket<long> tags = first;
        first.Commit(0);
        Bucket<long> second = buffer.GetBucket(4);                         // same cursor, same length
        Assert.Equal(first.Cursor, second.Cursor);
        if (mode != TagMode.None)
        {
            second.AddTag(new Mark());                                     // the commit takes the path with tags
            Assert.IsType<InvalidOperationException>(TagError(tags));
        }

        Assert.IsType<InvalidOperationException>(CommitError(ref commits, 4));
        Assert.IsType<InvalidOperationException>(CommitError(ref commitsNothing, 0));
        disposes.Dispose();                                                // a no-op, not a cancellation of the second bucket
        Assert.Equal(0, reader.Available);
        second.Commit(3);
        Assert.Equal(3, reader.Available);
        Assert.True(reader.TryRead(3, out Chunk<long> chunk));
        Assert.Equal(mode == TagMode.None ? 0 : 1, chunk.Tags.Length);
    }

    [Fact]
    public void BucketCopy_AfterItsOriginalWasCommitted_IsRefused()
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 13);
        Bucket<long> first = buffer.GetBucket(4);
        Bucket<long> copy = first;
        Bucket<long> empty = first;
        first.Commit(4);
        Assert.IsType<InvalidOperationException>(CommitError(ref copy, 4));
        Assert.IsType<InvalidOperationException>(CommitError(ref empty, 0));
        Assert.Equal(4, buffer.WriteCursor);
    }

    private sealed class Mark : ITag
    {
        public ulong Offset { get; set; }

        public string Key => "mark";
    }

    private static Exception? CommitError(ref Bucket<long> bucket, int count)
    {
        try
        {
            bucket.Commit(count);
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    private static Exception? TagError(Bucket<long> bucket)
    {
        try
        {
            bucket.AddTag(new Mark());
            return null;
        }
        catch (Exception ex)
        {
            return ex;
        }
    }

    // ------------------------------------------------------------------ W5: the caller's own spin

    private static readonly ReaderOptions s_spinForever = new() { SpinTime = Timeout.InfiniteTimeSpan, AsyncSpinTime = Timeout.InfiniteTimeSpan };

    [Fact]
    public async Task EndlessCallerSpin_HonoursTheTimeout()
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader = buffer.CreateReader(s_spinForever);
        var sw = Stopwatch.StartNew();
        Assert.False(await Task.Run(async () => await reader.Wait(1, TimeSpan.FromMilliseconds(100))).WaitAsync(s_hang));
        Assert.True(sw.ElapsedMilliseconds >= 80, $"elapsed {sw.ElapsedMilliseconds} ms");
    }

    [Fact]
    public async Task EndlessCallerSpin_HonoursCancellation()
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader = buffer.CreateReader(s_spinForever);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Task.Run(async () => await reader.Wait(1, cts.Token)).WaitAsync(s_hang));
        RingTestUtil.WriteSequence(buffer, 1, 1);
        Assert.True(await reader.Wait(1));
    }

    [Fact]
    public async Task FiniteCallerSpin_IsBoundedByTheTimeout()
    {
        using RingBuffer<long> buffer = RingBuffer<long>.Create(1 << 12);
        using RingReader<long> reader = buffer.CreateReader(new ReaderOptions { SpinTime = TimeSpan.FromSeconds(3), AsyncSpinTime = TimeSpan.FromSeconds(3) });
        var sw = Stopwatch.StartNew();
        Assert.False(await Task.Run(async () => await reader.Wait(1, TimeSpan.FromMilliseconds(100))).WaitAsync(s_hang));
        Assert.InRange(sw.ElapsedMilliseconds, 80, 1500);
    }

    // ------------------------------------------------------------------ W6: the stack of the code after an await

    [Fact]
    public void ContinuationOnTheWaiterThread_HasAnOrdinaryStack()
    {
        using ChildProcess child = ChildProcess.Start("deep-continuation", "4000");   // about 0.8 MB: fits every ordinary thread
        string line = child.ReadLine(RingTestUtil.Long);                    // a stack overflow closes stdout instead
        Assert.StartsWith("done depth=4000 thread=photone-wait-r", line);
        Assert.Equal(0, child.WaitForExit(RingTestUtil.Short));
    }

    // ------------------------------------------------------------------ W7: the type hash

    [Fact]
    public void TypeHash_OfGenericTypes_DoesNotDependOnAssemblyVersions()
    {
        Assert.Contains("Version=", typeof(KeyValuePair<int, int>).FullName);   // what used to be hashed
        Assert.Equal(
            Capacity.Fnv1a32("System.Collections.Generic.KeyValuePair`2[System.Int32,System.Int32]"),
            Capacity.TypeHash(typeof(KeyValuePair<int, int>)));
        Assert.Equal(
            Capacity.Fnv1a32("System.ValueTuple`2[System.Int32,System.Collections.Generic.KeyValuePair`2[System.Byte,System.Int64]]"),
            Capacity.TypeHash(typeof((int, KeyValuePair<byte, long>))));
        Assert.NotEqual(Capacity.TypeHash(typeof(KeyValuePair<int, int>)), Capacity.TypeHash(typeof(KeyValuePair<int, uint>)));
    }

    [Fact]
    public void TypeHash_OfNonGenericTypes_IsUnchanged()
    {
        Assert.Equal(Capacity.Fnv1a32("Photone.Ipc.Tests.Vec3"), Capacity.TypeHash(typeof(Vec3)));
        Assert.Equal(Capacity.Fnv1a32("Photone.Ipc.Tests.WaitAndBucketRegressionTests+Blocking"), Capacity.TypeHash(typeof(Blocking)));
        Assert.Equal(Capacity.Fnv1a32("System.Double"), Capacity.TypeHash(typeof(double)));
    }
}
