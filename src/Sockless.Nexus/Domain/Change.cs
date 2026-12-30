using System.Text.Json.Serialization;

namespace Sockless.Nexus.Domain;

/// <summary>What a person wants to change on a device. Only values, checked before they get here, and never a command.</summary>
[JsonDerivedType(typeof(SetReservation), "reservation")]
[JsonDerivedType(typeof(SetPortDescription), "port-description")]
[JsonDerivedType(typeof(SetPortEnabled), "port-enabled")]
[JsonDerivedType(typeof(SetPortVlans), "port-vlans")]
[JsonDerivedType(typeof(PowerCyclePort), "port-power-cycle")]
[JsonDerivedType(typeof(RestartAccessPoint), "restart")]
[JsonDerivedType(typeof(SetVlan), "vlan")]
[JsonDerivedType(typeof(SetGuestPower), "guest-power")]
[JsonDerivedType(typeof(SetGuestName), "guest-name")]
[JsonDerivedType(typeof(SetGuestTags), "guest-tags")]
[JsonDerivedType(typeof(SwitchPower), "switch")]
[JsonDerivedType(typeof(SetMachinePower), "machine-power")]
public closed record class ChangeRequest
{
    /// <summary>Someone can lose their connection. Asks for the password again.</summary>
    [JsonIgnore] public bool IsRisky => this is SetPortEnabled or SetPortVlans or SetGuestPower { Running: false } or SetVlan { Name: null } or SwitchPower { On: false } || IsAction;

    /// <summary>Something that happens once, instead of a setting. It can't be read back or undone.</summary>
    [JsonIgnore] public bool IsAction => this is PowerCyclePort or RestartAccessPoint or SetMachinePower;

    /// <summary>What the source calls the device, for a source that knows several.</summary>
    [JsonIgnore] public string? Key => this switch
    {
        PowerCyclePort change => change.Device,
        RestartAccessPoint change => change.Device,
        SetVlan change => change.Device,
        GuestChange change => change.Device,
        SetMachinePower change => change.Device,
        _ => null,
    };
}

/// <param name="Near">An address in the network that it is about, because a MAC address can have a reservation in each.</param>
/// <param name="Value">Null removes the reservation.</param>
public sealed record SetReservation(string Mac, string Near, ReservedAddress? Value) : ChangeRequest;
public sealed record ReservedAddress(string Ip, string? HostName, string? Description);

public closed record class PortChange(string Port) : ChangeRequest;
public sealed record SetPortDescription(string Port, string? Description) : PortChange(Port);
public sealed record SetPortEnabled(string Port, bool Enabled) : PortChange(Port);

/// <param name="Untagged">Null together with no tagged ones: nothing is set, and the switch decides.</param>
public sealed record SetPortVlans(string Port, int? Untagged, int[] Tagged) : PortChange(Port);

/// <summary>Takes the power from what is on the port for a moment.</summary>
public sealed record PowerCyclePort(string Device, string Port) : PortChange(Port);
public sealed record RestartAccessPoint(string Device) : ChangeRequest;

/// <summary>Whether a switch or controller knows a VLAN. That alone puts it on no port.</summary>
/// <param name="Name">Null removes it. Only for taking back what Nexus added.</param>
public sealed record SetVlan(string Device, int Id, string? Name) : ChangeRequest;

/// <summary>A virtual machine or container.</summary>
public closed record class GuestChange(string Device) : ChangeRequest;
public sealed record SetGuestPower(string Device, bool Running) : GuestChange(Device);
public sealed record SetGuestName(string Device, string? Name) : GuestChange(Device);
public sealed record SetGuestTags(string Device, string[] Tags) : GuestChange(Device);

/// <summary>
/// A real computer, without the help of its system. It is asked for once and never taken back: the way back from "on" would be to pull
/// the plug.
/// </summary>
public sealed record SetMachinePower(string Device, MachinePower To) : ChangeRequest;
public enum MachinePower { On, Off, Reset }

/// <summary>A light or plug in Home Assistant. Only made from a <see cref="SwitchLink"/>.</summary>
public sealed record SwitchPower(string HomeDevice, string Entity, string? Part, bool On) : ChangeRequest;

/// <summary>One line of a preview. Null means that nothing is set.</summary>
public sealed record ChangedValue(string What, string? Now, string? After);

/// <summary>
/// Proposed: a preview that nobody confirmed. Failed: nothing was changed. Undone: it was made and taken back. Unknown: contact was
/// lost halfway. Then nobody knows until the device can be read again, and Nexus never repeats it by itself.
/// </summary>
public enum ChangeOutcome { Proposed, Running, Applied, Undone, Failed, Unknown }

/// <summary>A change made by Nexus, from its preview to its outcome.</summary>
public sealed class Change
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public required ChangeRequest Request { get; init; }

    /// <summary>For people: "Turn off ge-0/0/7".</summary>
    public string Summary { get; init; } = "";
    public string By { get; init; } = "";
    public Guid? SourceId { get; init; }

    /// <summary>The device whose page it was started from. The name stays when the device is deleted.</summary>
    public Guid? DeviceId { get; set; }
    public string DeviceName { get; init; } = "";
    public List<ChangedValue> Values { get; init; } = [];
    public List<string> Affected { get; init; } = [];
    public List<string> Notes { get; init; } = [];

    /// <summary>What puts the old state back. Null for an action.</summary>
    public required ChangeRequest? Undo { get; init; }

    /// <summary>The change that this one takes back.</summary>
    public Guid? UndoOf { get; init; }
    public ChangeOutcome Outcome { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset ProposedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}
