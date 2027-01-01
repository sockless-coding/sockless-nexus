using System.Net;
using System.Net.NetworkInformation;
using Sockless.Nexus.Common;

namespace Sockless.Nexus.Domain;

public enum DeviceKind { Other, Router, Switch, AccessPoint, Server, VirtualMachine, Container, Computer, Phone, Printer, Camera, Storage, Ups, PatchPanel, WallOutlet, PowerStrip, SmartHome, SmartHomeHub, SmartPlug, Light, Sensor, RemoteControl, Thermostat, Blind, Lock, Speaker, Appliance, PowerOutlet, EnergyMeter }
public enum DeviceStatus { Active, Missing, Retired }

/// <summary>The phases of the mains that something is on. One that is wired to all three has all of them, and none means "not known".</summary>
[Flags]
public enum Phases { None = 0, L1 = 1, L2 = 2, L3 = 4 }

/// <summary>What can be both entered by a person and discovered by a source. Null means "not known".</summary>
public sealed class DeviceFacts
{
    public string? Name { get; set; }
    public DeviceKind? Kind { get; set; }
    public string? Manufacturer { get; set; }
    public string? Model { get; set; }
    public string? SerialNumber { get; set; }
    public string? Software { get; set; }
}

public sealed class Device
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>Only changed by people. Wins over <see cref="Discovered"/>.</summary>
    public DeviceFacts Entered { get; private set; } = new();

    /// <summary>Only changed by reconciliation.</summary>
    public DeviceFacts Discovered { get; private set; } = new();

    /// <summary>A kind that people here made up themselves. Entered by a person, and then <see cref="DeviceFacts.Kind"/> isn't. Every query loads it.</summary>
    public DeviceType? Type { get; private set; }
    public Guid? TypeId { get; private set; }

    public DeviceStatus Status { get; set; }
    public string? Owner { get; set; }
    public DateOnly? PurchasedOn { get; set; }
    public DateOnly? WarrantyEndsOn { get; set; }

    /// <summary>When its maker stops with fixes for it or its software. Entered by a person, for what Nexus can't find out.</summary>
    public DateOnly? SupportEndsOn { get; set; }
    public string? Notes { get; set; }
    public List<string> Tags { get; set; } = [];

    /// <summary>What it runs on, such as the server of a virtual machine. Entered by a person.</summary>
    public Guid? ParentId { get; set; }
    public Guid? DiscoveredParentId { get; set; }
    public Guid? HostId => ParentId ?? DiscoveredParentId;

    /// <summary>For a virtual machine or container, as its host last said. Null for everything else.</summary>
    public bool? IsRunning { get; set; }

    /// <summary>Only seen by a MAC address that a phone made up, and that it may not use again. Listed apart.</summary>
    public bool IsTransient { get; set; }
    public Guid? LocationId { get; set; }

    /// <summary>How it is wired, entered by a person. For what is plugged in, ask <see cref="Cabling.PhasesOf"/>.</summary>
    public Phases Phases { get; set; }
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public List<NetworkInterface> Interfaces { get; private set; } = [];

    /// <summary>Since when it is on the network without anyone having said that they know it. Null for a device that is known.</summary>
    public DateTimeOffset? NewSince { get; set; }

    /// <summary>Phones that make up an address come and go, so those are only new for a while.</summary>
    public static readonly TimeSpan TransientIsNew = TimeSpan.FromDays(7);

    public static System.Linq.Expressions.Expression<Func<Device, bool>> IsNew(DateTimeOffset now)
    {
        var since = now - TransientIsNew;
        return d => d.NewSince != null && d.Status != DeviceStatus.Retired && (!d.IsTransient || d.NewSince > since);
    }

    /// <summary>A person entered something about it.</summary>
    public bool IsTouched => Entered is not { Name: null, Kind: null, Manufacturer: null, Model: null, SerialNumber: null, Software: null }
        || TypeId is not null || Owner is not null || Notes is not null || Tags.Count > 0 || ParentId is not null || LocationId is not null || PurchasedOn is not null || WarrantyEndsOn is not null || SupportEndsOn is not null || Phases != Phases.None || Status == DeviceStatus.Retired;

    /// <summary>One that nobody named goes by its address, or a list of them would only say "Unnamed".</summary>
    public string Name => Entered.Name ?? Discovered.Name ?? (Interfaces.Find(i => i.Mac is not null)?.Mac is { } mac ? MacAddress.Format(mac) : "Unnamed");
    public DeviceKind Kind => Type?.Kind ?? Entered.Kind ?? Discovered.Kind ?? DeviceKind.Other;
    public string KindName => Type?.Name ?? Kind.Label();
    public string KindIcon => Type?.Icon ?? Kind.Icon();
    public bool IsSmartHome => Kind.IsSmartHome();

    /// <summary>
    /// It exists in another device and not by itself. Also when it is a router or a server to the network, such as a firewall in a
    /// virtual machine. Listed apart from what somebody can touch.
    /// </summary>
    public bool IsVirtual => !IsSmartHome && (HostId is not null || IsRunning is not null || Kind is DeviceKind.VirtualMachine or DeviceKind.Container);
    public string? Manufacturer => Entered.Manufacturer ?? Discovered.Manufacturer;
    public string? Model => Entered.Model ?? Discovered.Model;
    public string? SerialNumber => Entered.SerialNumber ?? Discovered.SerialNumber;
    public string? Software => Entered.Software ?? Discovered.Software;

    /// <summary>What a person says it is. Neither of them means: whatever the sources say.</summary>
    public void Choose(DeviceKind? kind, DeviceType? type) => (Entered.Kind, Type, TypeId) = (type is null ? kind : null, type, type?.Id);

    /// <summary>What sources say differently from what a person entered. Shown next to it, so that nothing is hidden.</summary>
    public IEnumerable<(string Field, string Value)> Overruled()
    {
        (string, string?, string?)[] all =
        [
            ("Name", Entered.Name, Discovered.Name), ("Kind", Type?.Name ?? Entered.Kind?.Label(), Discovered.Kind?.Label()), ("Manufacturer", Entered.Manufacturer, Discovered.Manufacturer),
            ("Model", Entered.Model, Discovered.Model), ("Serial number", Entered.SerialNumber, Discovered.SerialNumber), ("Software", Entered.Software, Discovered.Software),
        ];
        return from field in all where field.Item2 is not null && field.Item3 is not null && field.Item2 != field.Item3 select (field.Item1, field.Item3!);
    }

    public object Snapshot() => new
    {
        Name, Kind = Type?.Name ?? Kind.ToString(), Status = Status.ToString(), Manufacturer, Model, SerialNumber, Software, Owner, PurchasedOn, WarrantyEndsOn, SupportEndsOn, Notes, Tags, ParentId, LocationId, Phases = Phases.ToString(),
    };
}

public enum InterfaceKind { Physical, Virtual, Radio, Management }

/// <summary>Power over Ethernet. Null where it isn't known, or the port has none.</summary>
public enum Poe { Off, On, Delivering }

public sealed class NetworkInterface
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid DeviceId { get; set; }
    public string Name { get; set; } = "";
    public InterfaceKind Kind { get; set; }
    public PhysicalAddress? Mac { get; set; }
    public int? SpeedMbps { get; set; }
    public string? Description { get; set; }
    public bool? IsEnabled { get; set; }

    /// <summary>Whether there is a link. Only sources know.</summary>
    public bool? IsUp { get; set; }
    public Poe? Poe { get; set; }
    public int? UntaggedVlan { get; set; }
    public List<int> TaggedVlans { get; set; } = [];

    /// <summary>Entered by a person, also for a discovered port: what is behind it belongs to somebody else. See <see cref="Topology.Outside"/>.</summary>
    public bool LeadsToInternet { get; set; }

    /// <summary>The source it was discovered by. Null when a person entered it: then no source may change or remove it.</summary>
    public Guid? SourceId { get; set; }
    public List<InterfaceAddress> Addresses { get; private set; } = [];

    public object Snapshot() => new { Name, Kind = Kind.ToString(), Mac = Mac is null ? null : MacAddress.Format(Mac), SpeedMbps, Description, IsEnabled, Poe = Poe?.ToString(), UntaggedVlan, TaggedVlans, Addresses = Addresses.Select(a => a.Ip.ToString()) };
}

public enum Assignment { Unknown, Static, Reservation, Lease }

public sealed class InterfaceAddress
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid InterfaceId { get; set; }
    public required IPAddress Ip { get; set; }
    public Assignment Assignment { get; set; }
    public Guid? SourceId { get; set; }
    public DateTimeOffset? LastSeenAt { get; set; }
}
