namespace Sockless.Nexus.Domain;

/// <summary>
/// A kind of device that an Admin added, such as "Robot vacuum". It is only a name and an icon: what Nexus does with switches, routers
/// and the like depends on <see cref="DeviceKind"/>, so none of these can become one of those.
/// </summary>
public sealed class DeviceType
{
    /// <summary>In icons.svg, with what a person sees in the list.</summary>
    public static readonly IReadOnlyDictionary<string, string> Icons = new SortedDictionary<string, string>(StringComparer.Ordinal)
    {
        ["battery-100"] = "Battery", ["beaker"] = "Beaker", ["bell"] = "Bell", ["bolt"] = "Lightning", ["cpu-chip"] = "Chip", ["cursor-arrow-rays"] = "Pointer",
        ["device-tablet"] = "Tablet", ["eye"] = "Eye", ["fire"] = "Flame", ["floor-heating"] = "Floor heating", ["heat-pump"] = "Heat pump",
        ["key"] = "Key", ["light-bulb"] = "Light bulb", ["lock-closed"] = "Padlock", ["mouse"] = "Mouse", ["musical-note"] = "Music", ["power"] = "Power", ["puzzle-piece"] = "Puzzle piece", ["radio"] = "Radio",
        ["robot-vacuum"] = "Robot vacuum", ["signal"] = "Radio waves", ["speaker-wave"] = "Speaker", ["sun"] = "Sun", ["truck"] = "Vehicle", ["tv"] = "Television", ["video-camera"] = "Camera",
        ["washing-machine"] = "Washing machine", ["water-meter"] = "Water meter", ["window"] = "Window", ["wrench"] = "Tool",
    };

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";
    public string Icon { get; set; } = "cpu-chip";

    /// <summary>Listed under Smart home, instead of between the other devices.</summary>
    public bool IsSmartHome { get; set; }
    public DeviceKind Kind => IsSmartHome ? DeviceKind.SmartHome : DeviceKind.Other;

    public object Snapshot() => new { Name, Icon, IsSmartHome };
}

public static class DeviceKinds
{
    /// <summary>What is in a smart home. Not the hubs: those belong to the network.</summary>
    public static bool IsSmartHome(this DeviceKind kind) => kind is DeviceKind.SmartHome or DeviceKind.SmartPlug or DeviceKind.Light or DeviceKind.Sensor or DeviceKind.RemoteControl
        or DeviceKind.Thermostat or DeviceKind.Blind or DeviceKind.Lock or DeviceKind.Speaker or DeviceKind.Appliance;
}
