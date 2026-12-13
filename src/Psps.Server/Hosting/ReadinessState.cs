namespace Psps.Server.Hosting;

/// <summary>Singleton flag flipped once by <see cref="StartupInitializer"/>; <c>GET /readyz</c> reads it.</summary>
public sealed class ReadinessState
{
    private volatile bool _ready;

    public bool Ready
    {
        get => _ready;
        set => _ready = value;
    }
}
