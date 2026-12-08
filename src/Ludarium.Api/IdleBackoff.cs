namespace Ludarium.Api;

/// <summary>
/// Poll delay for the scan worker. Work is picked up within the minimum delay while anything is
/// happening; an idle worker stretches its polls step by step up to the maximum, and the first poll
/// that finds work returns it to the minimum.
/// </summary>
public sealed class IdleBackoff
{
    public static readonly TimeSpan DefaultMinimum = TimeSpan.FromMilliseconds(500);
    public static readonly TimeSpan DefaultMaximum = TimeSpan.FromSeconds(5);

    private readonly TimeSpan minimum;
    private readonly TimeSpan maximum;
    private TimeSpan current;

    public IdleBackoff() : this(DefaultMinimum, DefaultMaximum) { }

    public IdleBackoff(TimeSpan minimum, TimeSpan maximum)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(minimum, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfLessThan(maximum, minimum);
        this.minimum = minimum;
        this.maximum = maximum;
        current = minimum;
    }

    /// <summary>The delay to wait now; each idle poll after it waits half as long again, up to the maximum.</summary>
    public TimeSpan NextIdleDelay()
    {
        var delay = current;
        current = TimeSpan.FromTicks(Math.Min(maximum.Ticks, current.Ticks + current.Ticks / 2));
        return delay;
    }

    public void Reset() => current = minimum;
}
