namespace Sockless.Nexus.Protocol;

public enum UpsPower { Unknown, Mains, Battery, Bypass, Off }

/// <summary>A UPS that is connected to the machine of the agent, as the software there describes it.</summary>
/// <param name="Id">What stays the same: the program that knows it, and its name there. Such as "nut:ups".</param>
public sealed record UpsReport(string Id)
{
    public string? Name { get; init; }
    public string? Manufacturer { get; init; }
    public string? Model { get; init; }
    public string? SerialNumber { get; init; }
    public string? Firmware { get; init; }

    /// <summary>The software lost the UPS. Then nothing else in here is known.</summary>
    public bool IsLost { get; init; }
    public UpsPower Power { get; init; }
    public bool? IsCharging { get; init; }
    public bool IsBatteryLow { get; init; }
    public bool NeedsBattery { get; init; }
    public bool IsOverloaded { get; init; }

    /// <summary>It tries its battery, so running on that means nothing.</summary>
    public bool IsTesting { get; init; }

    /// <summary>What it says is wrong, in its own words.</summary>
    public string? Alarm { get; init; }
    public int? ChargePercent { get; init; }
    public int? RuntimeSeconds { get; init; }
    public int? LoadPercent { get; init; }
    public int? Watts { get; init; }
    public int? RatedWatts { get; init; }
    public int? RatedVoltAmperes { get; init; }
    public decimal? InputVolts { get; init; }
    public decimal? OutputVolts { get; init; }
    public decimal? BatteryVolts { get; init; }
    public int? Temperature { get; init; }
}
