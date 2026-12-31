namespace Sockless.Nexus.Domain;

/// <summary>
/// Which machines shut down when the battery of a UPS runs low. It does nothing until an Admin confirmed it, and any change to it takes
/// that back.
/// </summary>
public sealed class BatteryRule
{
    /// <summary>
    /// The agent reports every 2 minutes on battery, and a machine asks for work every minute or two. With less time left than this, it
    /// would come too late.
    /// </summary>
    public const int MinMinutes = 5;

    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>The UPS. It has one rule at most.</summary>
    public Guid DeviceId { get; set; }

    /// <summary>The agent that reads it. What another one says about this UPS doesn't count, or any machine could shut down the others.</summary>
    public Guid SourceId { get; set; }

    /// <summary>The agents of the machines.</summary>
    public List<Guid> Machines { get; set; } = [];

    /// <summary>At this charge in percent, or below. Null when it doesn't matter.</summary>
    public int? Charge { get; set; }

    /// <summary>With this much time left by the estimate of the UPS, or less. Null when it doesn't matter.</summary>
    public int? Minutes { get; set; }
    public string? ConfirmedBy { get; set; }

    /// <summary>Null while it is off.</summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    /// <summary>When the battery ran low in this power cut. Null when it didn't, and again once the power is back.</summary>
    public DateTimeOffset? StartedAt { get; set; }

    /// <summary>A UPS that says itself that its battery is nearly empty is always reason enough.</summary>
    public bool IsReached(UpsFact ups) => ups is { IsLost: false, IsOnBattery: true } && (ups.IsBatteryLow || ups.Charge <= Charge || ups.RuntimeSeconds <= Minutes * 60);

    public string When => string.Join(", or ", ((string?[])[Charge is { } charge ? $"its battery is at {charge}% or less" : null, Minutes is { } minutes ? $"it lasts {minutes} minutes or less" : null, "it says itself that its battery is nearly empty"]).OfType<string>());

    public object Snapshot() => new { Machines = Machines.Count, Charge, Minutes };
}
