namespace PoWatch.Shared.Autonomy;

/// <summary>Timestamped observation packet placed into an SPSC ring buffer for off-thread ML/RL workers.</summary>
public readonly record struct StampedPacket<T>(uint FrameSeq, double ObsTimeMs, ushort PolicyEpoch, T Payload);

/// <summary>Result of ingesting an asynchronous ML/RL output with deterministic stale-state handling.</summary>
public readonly record struct StaleIngestResult<T>(
    T Value,
    double ConfidenceWeight,
    double AgeMs,
    bool IsStale,
    bool UsedFallback,
    uint FrameSeq);

/// <summary>
/// Bounded fixed-capacity single-producer/single-consumer (SPSC) ring buffer with overwrite-oldest
/// semantics so slow devices drop stale observations instead of accumulating unbounded latency queues.
/// </summary>
public sealed class SpscObservationRing<T>
{
    private readonly StampedPacket<T>[] _slots;
    private readonly object _gate = new();
    private int _head;
    private int _tail;
    private int _count;
    private uint _nextSeq;

    public SpscObservationRing(int capacity = 4)
    {
        if (capacity is < 2 or > 64)
        {
            throw new ArgumentOutOfRangeException(nameof(capacity), "Ring capacity must be between 2 and 64.");
        }

        _slots = new StampedPacket<T>[capacity];
    }

    public int Capacity => _slots.Length;
    public int Count { get { lock (_gate) return _count; } }
    public long OverwrittenDrops { get; private set; }

    /// <summary>Writes an observation in O(1); overwrites the oldest unread slot if full.</summary>
    public uint Enqueue(double obsTimeMs, ushort policyEpoch, T payload)
    {
        lock (_gate)
        {
            var seq = ++_nextSeq;
            if (_count == _slots.Length)
            {
                _tail = (_tail + 1) % _slots.Length;
                _count--;
                OverwrittenDrops++;
            }

            _slots[_head] = new StampedPacket<T>(seq, obsTimeMs, policyEpoch, payload);
            _head = (_head + 1) % _slots.Length;
            _count++;
            return seq;
        }
    }

    /// <summary>Dequeues the oldest unread packet in O(1).</summary>
    public bool TryDequeue(out StampedPacket<T> packet)
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                packet = default;
                return false;
            }

            packet = _slots[_tail];
            _tail = (_tail + 1) % _slots.Length;
            _count--;
            return true;
        }
    }

    /// <summary>Drains to the newest packet, discarding older queued observations in O(N).</summary>
    public bool TryTakeLatest(out StampedPacket<T> latest, out int skipped)
    {
        lock (_gate)
        {
            if (_count == 0)
            {
                latest = default;
                skipped = 0;
                return false;
            }

            var lastIndex = (_head - 1 + _slots.Length) % _slots.Length;
            latest = _slots[lastIndex];
            skipped = _count - 1;
            _tail = _head;
            _count = 0;
            return true;
        }
    }
}

/// <summary>
/// Double-buffered (ping-pong) latest-wins action register for non-blocking main-thread ingest
/// with bounded linear staleness decay and deterministic fallback when inference results arrive late.
/// </summary>
public sealed class DoubleBufferedActionSlot<T>(double softHorizonMs, double maxHorizonMs)
{
    private readonly StampedPacket<T>[] _buffers = new StampedPacket<T>[2];
    private readonly object _gate = new();
    private int _activeIndex;
    private bool _hasValue;

    public double SoftHorizonMs { get; } = Math.Max(1.0, softHorizonMs);
    public double MaxHorizonMs { get; } = Math.Max(softHorizonMs + 1.0, maxHorizonMs);
    public long StaleFallbackCount { get; private set; }
    public long AppliedCount { get; private set; }

    /// <summary>Publishes a worker output into the back buffer and atomically flips the active slot.</summary>
    public void Publish(uint frameSeq, double obsTimeMs, ushort policyEpoch, T value)
    {
        lock (_gate)
        {
            // Ignore out-of-order packets older than the already-committed sequence within the same epoch.
            if (_hasValue
                && _buffers[_activeIndex].PolicyEpoch == policyEpoch
                && frameSeq < _buffers[_activeIndex].FrameSeq)
            {
                return;
            }

            var back = 1 - _activeIndex;
            _buffers[back] = new StampedPacket<T>(frameSeq, obsTimeMs, policyEpoch, value);
            _activeIndex = back;
            _hasValue = true;
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _hasValue = false;
        }
    }

    /// <summary>
    /// Reads the latest action in O(1), decaying confidence linearly between SoftHorizonMs and MaxHorizonMs
    /// and returning <paramref name="deterministicFallback"/> when stale, absent, or from an old policy epoch.
    /// </summary>
    public StaleIngestResult<T> Ingest(
        double nowMs,
        ushort expectedEpoch,
        T deterministicFallback,
        Func<T, T, double, T>? blend = null)
    {
        StampedPacket<T> current;
        bool has;
        lock (_gate)
        {
            has = _hasValue;
            current = _buffers[_activeIndex];
        }

        if (!has || current.PolicyEpoch != expectedEpoch)
        {
            StaleFallbackCount++;
            return new StaleIngestResult<T>(deterministicFallback, 0.0, double.PositiveInfinity, true, true, 0);
        }

        var ageMs = Math.Max(0.0, nowMs - current.ObsTimeMs);
        if (ageMs > MaxHorizonMs)
        {
            StaleFallbackCount++;
            return new StaleIngestResult<T>(deterministicFallback, 0.0, ageMs, true, true, current.FrameSeq);
        }

        if (ageMs <= SoftHorizonMs)
        {
            AppliedCount++;
            return new StaleIngestResult<T>(current.Payload, 1.0, ageMs, false, false, current.FrameSeq);
        }

        var weight = Math.Clamp(1.0 - ((ageMs - SoftHorizonMs) / (MaxHorizonMs - SoftHorizonMs)), 0.0, 1.0);
        var value = blend is not null ? blend(current.Payload, deterministicFallback, weight) : current.Payload;
        AppliedCount++;
        return new StaleIngestResult<T>(value, Math.Round(weight, 4), ageMs, true, false, current.FrameSeq);
    }
}
