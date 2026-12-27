using System.Text.Json.Serialization;

namespace Sockless.Nexus.Domain;

/// <summary>What a person wants to change on a device. Only values, checked before they get here, and never a command.</summary>
[JsonDerivedType(typeof(SetReservation), "reservation")]
[JsonDerivedType(typeof(SetPortDescription), "port-description")]
[JsonDerivedType(typeof(SetPortEnabled), "port-enabled")]
[JsonDerivedType(typeof(SetPortVlans), "port-vlans")]
public closed record class ChangeRequest
{
    /// <summary>Someone can lose their connection. Asks for the password again.</summary>
    [JsonIgnore] public bool IsRisky => this is SetPortEnabled or SetPortVlans;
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

    /// <summary>What puts the old state back.</summary>
    public required ChangeRequest Undo { get; init; }

    /// <summary>The change that this one takes back.</summary>
    public Guid? UndoOf { get; init; }
    public ChangeOutcome Outcome { get; set; }
    public string? Message { get; set; }
    public DateTimeOffset ProposedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? StartedAt { get; set; }
    public DateTimeOffset? EndedAt { get; set; }
}
