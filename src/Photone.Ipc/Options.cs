namespace Photone.Ipc;

/// <summary>Options for <see cref="RingBuffer{T}.Create"/> and <see cref="RingBuffer{T}.Open(string, RingBufferOptions?)"/>.</summary>
public sealed class RingBufferOptions
{
    /// <summary>
    /// Initial writer spin budget in <see cref="RingBuffer{T}.GetBucket"/> before a kernel wait (the full ring waits for a reader).
    /// Zero = block immediately; negative = spin forever. Default 20 µs. The budget adapts between 0 and <see cref="MaxSpinTime"/>.
    /// Readers whose process died are looked for every <see cref="LivenessCheckInterval"/> also while spinning.
    /// </summary>
    public TimeSpan SpinTime { get; init; } = TimeSpan.FromMicroseconds(20);

    /// <summary>
    /// Upper bound of the adaptive writer spin budget. <see langword="null"/> (default) = <see cref="SpinTime"/>: the budget never exceeds it but drops
    /// to zero while space keeps arriving later than that. Larger values spin through any wait shorter than this bound (lower latency, more CPU).
    /// </summary>
    public TimeSpan? MaxSpinTime { get; init; }

    /// <summary>
    /// How often a waiting writer looks for readers whose process died: while it spins, and while it is blocked (there only a backstop, for readers whose
    /// process handle is unavailable). Default 10 ms.
    /// </summary>
    public TimeSpan LivenessCheckInterval { get; init; } = TimeSpan.FromMilliseconds(10);

    /// <summary>How long <c>Open</c> waits for the creator to finish initialising (creator liveness is checked meanwhile). Default 5 s.</summary>
    public TimeSpan InitializationTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Exact 64 KiB-aligned base address to request (creator only). <see langword="null"/> = hashed hint in the quiet window; 0 = no hint.</summary>
    public ulong? PreferredBaseAddress { get; init; }

    /// <summary>Touch every data page once at creation (removes first-touch page faults from the hot path). Default <see langword="true"/>.</summary>
    public bool PreFault { get; init; } = true;

    /// <summary>
    /// Pool to take the shared-memory mapping from and to return it to when the buffer is released (creator and opener; see <see cref="RingBufferPool"/>).
    /// <see langword="null"/> (default) = every buffer maps and unmaps its own section.
    /// </summary>
    public RingBufferPool? Pool { get; init; }

    /// <summary>
    /// Creator only: whether the buffer carries stream tags, and who can read them. <see cref="TagMode.None"/> (default): no tags.
    /// <see cref="TagMode.InProcess"/>: tag objects for the readers of the writer's own <see cref="RingBuffer{T}"/>, never serialized.
    /// <see cref="TagMode.CrossProcess"/>: also serialized with <see cref="TagSerializer"/> for readers in every process (it must be set). Tag memory grows
    /// with the tags that readers have not read past yet; there is no capacity to choose. See <see cref="Bucket{T}.AddTag{TTag}"/>.
    /// </summary>
    public TagMode Tags { get; init; }

    /// <summary>
    /// Creator only: the most tags the writer keeps for the slowest reader before a commit waits for it. 0 (the default) = no limit: tag memory grows with
    /// what the readers have not read past, which the data ring's back-pressure already bounds. A limit makes a commit that would exceed it wait, exactly
    /// as <see cref="RingBuffer{T}.GetBucket"/> waits for space; <see cref="RingBuffer{T}.Dispose"/> from another thread ends such a wait. Size it above the
    /// tags of the largest chunk a reader waits for: every reader waiting for more elements than are published while the writer waits for them to read
    /// past tags is a deadlock, which nothing breaks.
    /// </summary>
    public long MaxUnreadTags { get; init; }

    /// <summary>
    /// Creator only, <see cref="TagMode.CrossProcess"/> only: the same limit in bytes of tag records (the memory the writer holds for the slowest reader).
    /// 0 (the default) = no limit. Both limits can be set; the commit waits while either is exceeded.
    /// </summary>
    public long MaxUnreadTagBytes { get; init; }

    /// <summary>
    /// How this process turns tags into bytes and back: the writer of a <see cref="TagMode.CrossProcess"/> buffer serializes with it, and readers of a buffer
    /// opened from another process deserialize with it. <see langword="null"/> (default): such readers deliver every tag as an <see cref="UnknownTag"/>.
    /// Typically <c>new JsonTagSerializer().Register&lt;MyTag&gt;()</c>. Not used with <see cref="TagMode.InProcess"/>.
    /// </summary>
    public ITagSerializer? TagSerializer { get; init; }

    internal static readonly RingBufferOptions Default = new();
}

/// <summary>Options for <see cref="RingBuffer{T}.CreateReader"/>.</summary>
public sealed class ReaderOptions
{
    /// <summary>
    /// Initial spin budget of a wait before it blocks in the kernel (<see cref="RingReader{T}.WaitSync(int)"/> on the calling thread,
    /// <see cref="RingReader{T}.Wait(int, CancellationToken)"/> on the reader's waiter thread). Zero = block immediately; negative = spin forever.
    /// Default 20 µs. The budget adapts between 0 and <see cref="MaxSpinTime"/> from the gaps the reader actually observes.
    /// </summary>
    public TimeSpan SpinTime { get; init; } = TimeSpan.FromMicroseconds(20);

    /// <summary>
    /// Upper bound of the adaptive spin budget. <see langword="null"/> (default) = <see cref="SpinTime"/>: the reader never spins longer than that, and stops
    /// spinning altogether while data keeps arriving later than that. A larger bound makes the reader spin through every gap shorter than it: delivery latency
    /// drops from a kernel wake-up (about 8 µs, or 60 µs once the core has gone into a deep idle state) to well under a microsecond, at the cost of up to
    /// one core while traffic is that dense. Typical low-latency setting: 1-2 ms.
    /// </summary>
    public TimeSpan? MaxSpinTime { get; init; }

    /// <summary>
    /// Spin budget of <see cref="RingReader{T}.Wait(int, CancellationToken)"/> on the caller's thread before handing the wait to the waiter thread
    /// (never more than the current adaptive budget, nor than the timeout; cancellation ends it). Default 5 µs.
    /// </summary>
    public TimeSpan AsyncSpinTime { get; init; } = TimeSpan.FromMicroseconds(5);

    /// <summary>
    /// Run the continuation of a suspended <see cref="RingReader{T}.Wait(int, CancellationToken)"/> directly on the reader's waiter thread instead of queueing
    /// it to the thread pool. Default <see langword="true"/>.
    /// <para>
    /// An <c>await</c> loop over the reader then runs on that thread (a thread that exists only for this reader, with the process's default stack size)
    /// until it awaits something else. A further <c>Wait</c> made there returns a pending task when the data is not there yet, as on any other thread, and
    /// is served as soon as the loop awaits it: no thread hop, no system call beyond the kernel wait itself. Measured cross-process, this turns an awaited
    /// delivery from 20-30 µs into the spinning latency of <see cref="RingReader{T}.WaitSync(int)"/>, and avoids the thread-pool stalls that spinning
    /// readers otherwise provoke.
    /// </para>
    /// <para>
    /// Code on that thread that has to block should call <see cref="RingReader{T}.WaitSync(int)"/>. Blocking there on a task that depends on a <c>Wait</c>
    /// of this reader works, but the wait starts only after some 15-50 ms, when the reader notices and moves its waiter to another thread.
    /// </para>
    /// <para>
    /// Set it to <see langword="false"/> when the code after the <c>await</c> must run on the thread pool. Ignored when the awaiting code captured a
    /// synchronization context.
    /// </para>
    /// </summary>
    public bool AllowSynchronousContinuations { get; init; } = true;

    internal static readonly ReaderOptions Default = new();
}
