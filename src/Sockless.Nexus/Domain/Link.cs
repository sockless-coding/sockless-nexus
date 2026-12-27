namespace Sockless.Nexus.Domain;

/// <summary>Where a person says that a device is plugged in. One for each device. Wins over what is worked out.</summary>
public sealed class Link
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public Guid? InterfaceId { get; set; }
    public Guid UplinkId { get; set; }
    public Guid? UplinkInterfaceId { get; set; }
}

/// <summary>
/// Something that changes must not cut off, entered by an Admin: a device from which everything has to stay reachable, or one port.
/// </summary>
public sealed class Protection
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }

    /// <summary>Null when it is about the device and its whole way to what Nexus manages.</summary>
    public Guid? InterfaceId { get; init; }

    /// <summary>Nexus itself runs here.</summary>
    public bool IsNexus { get; init; }
}
