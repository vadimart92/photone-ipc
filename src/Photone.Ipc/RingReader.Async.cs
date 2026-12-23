using System.Diagnostics;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Threading.Tasks.Sources;
using Photone.Ipc.Internal;

namespace Photone.Ipc;

public sealed unsafe partial class RingReader<T> : IValueTaskSource<bool>, ITakeoverWatched
{
    /// <summary>An idle waiter thread retires after this long without a request (a new one is started by the next suspending <see cref="Wait(int, CancellationToken)"/>).</summary>
    private const int WaiterIdleExitMs = 5_000;

    // _request
    private const int RequestNone = 0;
    private const int RequestArmed = 1;                         // made on another thread: the waiter thread was signalled if it was parked
    private const int RequestDeferred = 2;                      // made on the waiter thread, by code its loop is running: taken when that code returns
    private const int RequestTakenOver = 3;                     // a deferred request is moving to a new waiter thread: the old one leaves its loop

    private ManualResetValueTaskSourceCore<bool> _vts;
    private Thread? _waiter;
    private readonly AutoResetEvent _arm = new(false);          // process-local: wakes a parked waiter thread
    private readonly object _gate = new();                      // guards _waiter against the idle-retire race (slow path only)
    private int _request;                                       // RequestNone, or a Wait that no waiter thread has taken yet
    private int _waiterParked;                                  // 1 = the waiter thread is blocked (or about to block) on _arm and must be signalled
    private long _asyncTarget;
    private long _asyncDeadline;
    private int _cancelRequested;
    private int _exit;
    private Thread? _deferredBy;                                // the thread that made the last deferred request
    private int _watched;                                       // 1 = TakeoverWatch looks at this reader on every tick
    private int _deferredCount;                                 // identifies the deferred request a tick saw
    private int _tickDeferred;                                  // _deferredCount at the last tick (watch thread only, but for the start)
    private CancellationTokenRegistration _ctr;
    private CancellationToken _ct;

    /// <summary>
    /// Awaitable wait for at least <paramref name="count"/> readable elements. <see langword="true"/>: satisfied. <see langword="false"/>: the writer
    /// closed/terminated and fewer than <paramref name="count"/> elements will ever arrive (drain with <see cref="TryRead"/>/<see cref="Available"/>; see <see cref="Status"/>).
    /// <c>count == 0</c> ⇒ <see langword="true"/>. One outstanding <c>Wait</c>/<c>WaitSync</c> per reader; the returned task must be awaited exactly once.
    /// The wait itself runs on the reader's waiter thread, which spins for the adaptive budget before it blocks (see <see cref="ReaderOptions.MaxSpinTime"/>).
    /// To block a thread, call <see cref="WaitSync(int)"/> instead of blocking on the returned task (see <see cref="ReaderOptions.AllowSynchronousContinuations"/>).
    /// NOTE: a <see cref="Chunk{T}"/> may cross an <c>await</c> - its <see cref="Chunk{T}.Data"/> is <see cref="ReadOnlyMemory{T}"/> - but it points into the
    /// ring: do not <see cref="Advance"/> past a chunk while an awaited operation still reads it.
    /// </summary>
    /// <remarks>
    /// SIZING: keep <paramref name="count"/> plus the largest bucket the writer reserves within the capacity; otherwise this wait and the writer's
    /// <see cref="RingBuffer{T}.GetBucket"/> can wait for each other forever (see there).
    /// </remarks>
    /// <exception cref="OperationCanceledException">Cancelled (via the returned task).</exception>
    /// <exception cref="ReaderEvictedException">The slot was taken away (via the returned task).</exception>
    /// <exception cref="ObjectDisposedException">The reader was disposed (via the returned task when disposed while waiting).</exception>
    /// <exception cref="ArgumentOutOfRangeException"><paramref name="count"/> exceeds the capacity.</exception>
    public ValueTask<bool> Wait(int count, CancellationToken cancellationToken = default) => Wait(count, Timeout.InfiniteTimeSpan, cancellationToken);

    /// <summary>
    /// Awaitable wait with a timeout: <see langword="false"/> on timeout (<see cref="TimeSpan.Zero"/> polls once, without spinning), or when the
    /// writer closed/terminated and fewer than <paramref name="count"/> elements will ever arrive. See <see cref="Wait(int, CancellationToken)"/>.
    /// </summary>
    public ValueTask<bool> Wait(int count, TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();
        if ((uint)count > (uint)_capacity)
        {
            throw new ArgumentOutOfRangeException(nameof(count), count, "count must be between 0 and Capacity.");
        }

        if (count == 0)
        {
            return new ValueTask<bool>(true);
        }

        long target = _r + count;
        if (_wc >= target || PollWriteCursor(target))
        {
            return new ValueTask<bool>(true);                       // hot path: no state, no thread
        }

        if (timeout == TimeSpan.Zero)
        {
            return new ValueTask<bool>(false);                      // poll semantics, identical to WaitSync(count, TimeSpan.Zero)
        }

        long deadline = SpinClock.ToDeadline(timeout);
        bool onWaiterThread = Thread.CurrentThread == Volatile.Read(ref _waiter);
        BeginWait();                                                // before the spin: Dispose must not unmap what it polls
        long callerSpin = Math.Min(_asyncSpinTicks, _spin.Window);  // never more than the adaptive budget: no spinning on the caller when gaps are long
        if (callerSpin > 0)
        {
            long start = Stopwatch.GetTimestamp();
            if (SpinUntil(target, Math.Min(callerSpin, deadline - start), honorCancel: false, cancellationToken))
            {
                if (onWaiterThread && _spin.IsAdaptive)
                {
                    _spin.OnSatisfied(Stopwatch.GetTimestamp() - start);   // an await loop on the waiter thread: the policy has to see its short gaps too
                }

                Volatile.Write(ref _waitOutstanding, 0);
                return new ValueTask<bool>(true);
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            Volatile.Write(ref _waitOutstanding, 0);
            return ValueTask.FromCanceled<bool>(cancellationToken);
        }

        _vts.Reset();
        short token = _vts.Version;
        _asyncTarget = target;
        _asyncDeadline = deadline;
        Volatile.Write(ref _cancelRequested, 0);
        _ct = cancellationToken;
        _ctr = cancellationToken.CanBeCanceled
            ? cancellationToken.UnsafeRegister(static (s, _) => ((RingReader<T>)s!).OnCancel(), this)
            : default;
        if (onWaiterThread)
        {
            Defer();
            return new ValueTask<bool>(this, token);
        }

        try
        {
            Arm();
        }
        catch
        {
            // the waiter thread could not be started (resource exhaustion): undo the arm so the reader stays usable
            Interlocked.Exchange(ref _request, 0);
            _ctr.Dispose();
            _ctr = default;
            Volatile.Write(ref _waitOutstanding, 0);
            throw;
        }

        return new ValueTask<bool>(this, token);
    }

    /// <summary>
    /// <c>Wait</c> made on the reader's own waiter thread, i.e. by a synchronous continuation of the previous wait. The waiter loop is below that code on the
    /// stack, so the request is left for it: an <c>await</c> returns to the loop within nanoseconds, and the loop serves the request without a system call or
    /// a thread hop. Code that does something else first (cancels, awaits another task too) gets a pending task, as on any other thread. Code that never
    /// returns because it blocks on the result is noticed by <see cref="TakeoverWatch"/>, which moves the loop to another thread.
    /// <para>
    /// Dekker pair with <see cref="ITakeoverWatched.OnTakeoverTick"/>: this stores <c>_request</c> (full fence) and then loads <c>_watched</c>; the tick clears
    /// <c>_watched</c> (full fence) and then loads <c>_request</c>. So a deferred request is always watched.
    /// </para>
    /// </summary>
    private void Defer()
    {
        _deferredBy = Thread.CurrentThread;
        _deferredCount++;
        Interlocked.Exchange(ref _request, RequestDeferred);
        if (Volatile.Read(ref _watched) == 0 && Interlocked.Exchange(ref _watched, 1) == 0)
        {
            Watch();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void Watch()
    {
        Volatile.Write(ref _tickDeferred, _deferredCount - 1);      // the first tick may come at once: only the second one may take this request over
        try
        {
            TakeoverWatch.Add(this);
        }
        catch (Exception ex) when (ex is OutOfMemoryException or ThreadStartException)
        {
            Volatile.Write(ref _watched, 0);                        // no thread to be had: the request is pending and an await is served as usual; the next one tries again
        }
    }

    /// <summary>
    /// Watch thread: takes a request over that was there at the previous tick already. A loop that keeps up stays watched while a request happens to be
    /// deferred at the tick; otherwise its next one starts the watch again. Either way that is once per tick at most, not once per wait.
    /// </summary>
    bool ITakeoverWatched.OnTakeoverTick()
    {
        if (Volatile.Read(ref _request) != RequestDeferred)
        {
            Interlocked.Exchange(ref _watched, 0);                  // full fence: Dekker pair with Defer
            return Volatile.Read(ref _request) == RequestDeferred && Interlocked.Exchange(ref _watched, 1) == 0;
        }

        int deferred = Volatile.Read(ref _deferredCount);
        if (deferred != Volatile.Read(ref _tickDeferred))
        {
            Volatile.Write(ref _tickDeferred, deferred);
            return true;
        }

        Interlocked.Exchange(ref _watched, 0);
        TakeOverDeferred();
        return false;
    }

    /// <summary>
    /// Moves a deferred request, and with it the waiter loop, to a new thread, because the code running on the waiter thread does not return to the loop
    /// (typically it blocks on that very request). The old thread leaves the loop when that code returns. It cannot be parked or serving meanwhile: only
    /// code the loop is running defers a request, and the loop's next step is to take it (one compare-exchange decides between the two).
    /// </summary>
    private void TakeOverDeferred()
    {
        Exception failure;
        lock (_gate)
        {
            if (Interlocked.CompareExchange(ref _request, RequestTakenOver, RequestDeferred) != RequestDeferred)
            {
                return;                                             // the loop took it after all
            }

            _counters.Takeovers++;
            try
            {
                StartWaiterThread();                                // publishes the new _waiter; the new thread then clears RequestTakenOver
                return;
            }
            catch (Exception ex)                                    // resource exhaustion: nobody else would ever complete the wait
            {
                Volatile.Write(ref _request, RequestNone);          // after _waiter = null (StartWaiterThread): the old thread leaves in any case
                failure = ex;
            }
        }

        _ctr.Dispose();
        _ctr = default;
        Volatile.Write(ref _waitOutstanding, 0);
        _vts.SetException(failure);
    }

    private void OnCancel()
    {
        Volatile.Write(ref _cancelRequested, 1);
        _backend.WakeReader(_slot);                                 // wake our own waiter thread if it is blocked; a stale set is harmless
    }

    /// <summary>
    /// Hands the pending request to the waiter thread. Dekker pair with the waiter's park: we store <c>_request</c> (full fence) and then load
    /// <c>_waiterParked</c>; the waiter stores <c>_waiterParked</c> (full fence) and then loads <c>_request</c>. So either the waiter sees the request and does
    /// not park, or we see it parked and signal it. While the waiter is spinning arming costs no system call. (On the waiter thread itself:
    /// <see cref="Defer"/>.)
    /// </summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void Arm()
    {
        Interlocked.Exchange(ref _request, RequestArmed);
        if (Volatile.Read(ref _waiterParked) != 0 || _waiter is null)
        {
            ArmSlow();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private void ArmSlow()
    {
        lock (_gate)
        {
            if (_waiter is null)
            {
                StartWaiterThread();
                return;
            }
        }

        _counters.ArmSignals++;
        _arm.Set();
    }

    /// <summary>
    /// Starts a thread that becomes the waiter (under <c>_gate</c>). With synchronous continuations it runs the caller's code after each <c>await</c>, so it
    /// gets the process's default stack size, as a thread-pool thread does; otherwise it runs nothing but <see cref="WaiterLoop"/>.
    /// </summary>
    private void StartWaiterThread()
    {
        Volatile.Write(ref _waiterParked, 0);
        var t = new Thread(WaiterLoop, _options.AllowSynchronousContinuations ? 0 : 256 * 1024)
        {
            IsBackground = true,
            Name = "photone-wait-r" + _slot.ToString(CultureInfo.InvariantCulture),
        };
        Volatile.Write(ref _waiter, t);                             // before Start: a synchronous continuation on the new thread must recognise it
        try
        {
            t.Start();
        }
        catch
        {
            Volatile.Write(ref _waiter, null);
            Volatile.Write(ref _waiterParked, 1);                   // the next Arm takes the slow path again
            throw;
        }
    }

    private void StopWaiterThread()
    {
        Thread? waiter;
        lock (_gate)
        {
            waiter = _waiter;
        }

        if (waiter is null)
        {
            return;
        }

        Volatile.Write(ref _exit, 1);
        if (waiter == Thread.CurrentThread)
        {
            return;                                                 // Dispose from a synchronous continuation: the loop exits when control returns to it
        }

        _arm.Set();
        waiter.Join();
    }

    /// <summary>Dispose on the waiter thread itself: an armed request that the loop has not taken yet is completed here with <see cref="ObjectDisposedException"/>.</summary>
    private void CompletePendingRequestOnDispose()
    {
        int request = Volatile.Read(ref _request);
        if (Volatile.Read(ref _waitOutstanding) == 0 || request is RequestNone or RequestTakenOver
            || Interlocked.CompareExchange(ref _request, RequestNone, request) != request)
        {
            return;                                                 // nothing pending, or a new waiter thread is about to complete it
        }

        _ctr.Dispose();
        _ctr = default;
        Volatile.Write(ref _waitOutstanding, 0);
        _vts.SetException(new ObjectDisposedException(GetType().FullName));
    }

    private void WaiterLoop()
    {
        Thread self = Thread.CurrentThread;
        if (Volatile.Read(ref _request) == RequestTakenOver)
        {
            Volatile.Write(ref _request, RequestNone);              // this thread took the loop over from one that runs the caller's code; _waiter is this thread already
            Serve();
        }

        while (true)
        {
            int request = Volatile.Read(ref _request);              // acquire: any value stored after a takeover makes the new _waiter visible
            if (Volatile.Read(ref _exit) != 0 || request == RequestTakenOver || Volatile.Read(ref _waiter) != self)
            {
                return;                                             // disposed, or another thread runs the loop now
            }

            if (request != RequestNone)
            {
                if (Interlocked.CompareExchange(ref _request, RequestNone, request) == request)
                {
                    Serve();
                }

                continue;
            }

            long idleStart = Stopwatch.GetTimestamp();
            if (SpinForRequest(idleStart))
            {
                if (_idleSpin.IsAdaptive)
                {
                    _idleSpin.OnSatisfied(Stopwatch.GetTimestamp() - idleStart);
                }

                continue;
            }

            Interlocked.Exchange(ref _waiterParked, 1);             // full fence: Dekker pair with Arm
            if (Volatile.Read(ref _request) == 0 && Volatile.Read(ref _exit) == 0)
            {
                bool signaled;
                try
                {
                    signaled = _arm.WaitOne(WaiterIdleExitMs);
                }
                catch (ObjectDisposedException)
                {
                    return;                                         // Dispose raced with an idle park: nothing is pending
                }

                if (!signaled)
                {
                    lock (_gate)
                    {
                        if (Volatile.Read(ref _request) == 0)
                        {
                            _waiter = null;                         // retire (lets an abandoned reader be collected); _waiterParked stays 1, so the next Arm starts a thread
                            return;
                        }
                    }
                }
            }

            Volatile.Write(ref _waiterParked, 0);
            if (Volatile.Read(ref _request) != 0)
            {
                _idleSpin.OnSatisfied(Stopwatch.GetTimestamp() - idleStart);
            }
        }
    }

    /// <summary>Spins for the adaptive idle budget waiting for the next request (a consumer that re-arms quickly never needs the arm system call).</summary>
    private bool SpinForRequest(long start)
    {
        long budget = _idleSpin.Window;
        if (budget <= 0)
        {
            return false;
        }

        long end = budget >= long.MaxValue - start ? long.MaxValue : start + budget;
        int i = 0;
        while (true)
        {
            if (Volatile.Read(ref _request) != 0 || Volatile.Read(ref _exit) != 0)
            {
                return true;
            }

            Thread.SpinWait(1);
            if ((++i & 15) == 0 && end != long.MaxValue && Stopwatch.GetTimestamp() >= end)
            {
                return false;
            }
        }
    }

    private void Serve()
    {
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        bool result = false;
        Exception? ex = null;
        try
        {
            result = WaitCore(_asyncTarget, _asyncDeadline, honorCancel: true);
        }
        catch (Exception e)
        {
            ex = e;                                                 // OperationCanceled / ReaderEvicted / ObjectDisposed / PhotoneIpc
        }

        _ctr.Dispose();
        _ctr = default;
        _counters.WaiterAllocatedBytes += GC.GetAllocatedBytesForCurrentThread() - allocated;
        Volatile.Write(ref _waitOutstanding, 0);                    // before completion: the continuation may call Wait again
        if (ex is not null)
        {
            _vts.SetException(ex);
        }
        else
        {
            _vts.SetResult(result);                                 // thread pool, or (AllowSynchronousContinuations) right here on this thread
        }
    }

    bool IValueTaskSource<bool>.GetResult(short token)
    {
        if (_vts.GetStatus(token) == ValueTaskSourceStatus.Pending && Thread.CurrentThread == _deferredBy)
        {
            CompleteSynchronously(token);
        }

        return _vts.GetResult(token);
    }

    /// <summary>
    /// <c>Wait(n).GetAwaiter().GetResult()</c> on a thread that runs, or ran until a takeover, this reader's waiter loop. Reading the result of a pending value
    /// task is an error elsewhere, but code that continues on the waiter thread may rely on it (a wait made there used to complete synchronously). A deferred
    /// request is served right here; one that belongs to another thread by now is waited for.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private void CompleteSynchronously(short token)
    {
        if (Interlocked.CompareExchange(ref _request, RequestNone, RequestDeferred) == RequestDeferred)
        {
            Serve();
            return;
        }

        using var completed = new ManualResetEventSlim();
        _vts.OnCompleted(static s => ((ManualResetEventSlim)s!).Set(), completed, token, ValueTaskSourceOnCompletedFlags.None);
        completed.Wait();
    }

    ValueTaskSourceStatus IValueTaskSource<bool>.GetStatus(short token) => _vts.GetStatus(token);

    void IValueTaskSource<bool>.OnCompleted(Action<object?> continuation, object? state, short token, ValueTaskSourceOnCompletedFlags flags)
        => _vts.OnCompleted(continuation, state, token, flags);
}
