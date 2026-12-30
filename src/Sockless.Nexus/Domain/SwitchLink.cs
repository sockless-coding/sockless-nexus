namespace Sockless.Nexus.Domain;

/// <summary>
/// An Admin said that this light or switch of a Home Assistant is this device, and that it may be switched from here. Nothing else of
/// what Home Assistant controls can be switched by Nexus.
/// </summary>
public sealed class SwitchLink
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid SourceId { get; init; }

    /// <summary>What Home Assistant calls it, such as "light.desk". A person can give that name to something else.</summary>
    public string Entity { get; init; } = "";

    /// <summary>The id of its device in Home Assistant, which stays. Both have to fit, or nothing is switched.</summary>
    public string HomeDevice { get; init; } = "";

    /// <summary>Which part, for a device with several, such as "Left".</summary>
    public string? Part { get; set; }

    /// <summary>Something depends on its power. Then switching it needs a preview and an Admin, like any other change.</summary>
    public bool IsImportant { get; set; }

    public SwitchPower To(bool on) => new(HomeDevice, Entity, Part, on);
    public object Snapshot() => new { DeviceId, SourceId, Entity, Part, IsImportant };
}
