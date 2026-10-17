namespace Tme.Core.Ether;

/// <summary>
/// Köprü sayaçları. "Up" = cihaz→mux yönü (controller tarafında yerel→uzak); "Down" = mux→cihaz.
/// İş parçacığı güvenli (Interlocked).
/// </summary>
public sealed class EtherStats
{
    private long _bytesUp, _bytesDown, _framesUp, _framesDown, _macsLearned;

    public long BytesUp => Interlocked.Read(ref _bytesUp);
    public long BytesDown => Interlocked.Read(ref _bytesDown);
    public long FramesUp => Interlocked.Read(ref _framesUp);
    public long FramesDown => Interlocked.Read(ref _framesDown);
    public long MacsLearned => Interlocked.Read(ref _macsLearned);

    internal void AddUp(int bytes) { Interlocked.Add(ref _bytesUp, bytes); Interlocked.Increment(ref _framesUp); }
    internal void AddDown(int bytes) { Interlocked.Add(ref _bytesDown, bytes); Interlocked.Increment(ref _framesDown); }
    internal void SetMacsLearned(int count) => Interlocked.Exchange(ref _macsLearned, count);

    public EtherStatsSnapshot Snapshot() => new()
    {
        BytesUp = BytesUp, BytesDown = BytesDown, FramesUp = FramesUp, FramesDown = FramesDown, MacsLearned = MacsLearned,
    };
}

/// <summary>EtherState.stats için anlık değer.</summary>
public sealed record EtherStatsSnapshot
{
    public long BytesUp { get; init; }
    public long BytesDown { get; init; }
    public long FramesUp { get; init; }
    public long FramesDown { get; init; }
    public long MacsLearned { get; init; }
}

/// <summary>Köprü davranış ayarları.</summary>
public sealed record EtherBridgeOptions
{
    /// <summary>Enjekte edilen çerçevenin yakalamada ele alınma (döngü önleme) penceresi.</summary>
    public TimeSpan LoopWindow { get; init; } = TimeSpan.FromMilliseconds(1500);
    /// <summary>MAC öğrenme girdisinin geçerlilik süresi.</summary>
    public TimeSpan MacTtl { get; init; } = TimeSpan.FromMinutes(5);
    public bool EnableLoopPrevention { get; init; } = true;
    public bool EnableMacLearning { get; init; } = true;

    public static EtherBridgeOptions Default { get; } = new();
}
