namespace Psps.Core.Time;

public interface IClock
{
    DateTimeOffset UtcNow { get; }
}
