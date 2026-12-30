using System.Net;

namespace Sockless.Nexus.Domain;

/// <summary>Who gets in. Unknown counts as open, so that nothing exposed is hidden.</summary>
public enum SiteAccess { Unknown, Public, AllowCountries, BlockCountries, LanOnly }

/// <param name="Summary">The policy in words, from its own system.</param>
public sealed record AccessFact(string Name, SiteAccess Kind, string? Summary)
{
    public bool IsOpen => Kind != SiteAccess.LanOnly;
}

/// <param name="Access">Null when that of the site applies.</param>
/// <param name="SkipsSignIn">Open without the sign-in service of the site.</param>
public sealed record SitePathFact(string Path, string Backend, AccessFact? Access, bool SkipsSignIn);

/// <summary>A site that a reverse proxy publishes.</summary>
/// <param name="Key">The source's own id for it.</param>
public sealed record SiteFact(string Key)
{
    public string Name { get; init; } = "";
    public List<string> Hostnames { get; init; } = [];
    public bool IsEnabled { get; init; }
    public bool InMaintenance { get; init; }

    /// <summary>Null when visitors are sent to <see cref="RedirectsTo"/>.</summary>
    public string? Backend { get; init; }
    public string? RedirectsTo { get; init; }
    public AccessFact Access { get; init; } = new("", SiteAccess.Unknown, null);

    /// <summary>The service where visitors sign in first.</summary>
    public string? SignIn { get; init; }

    /// <summary>How strictly requests are inspected. Null when they aren't.</summary>
    public string? Firewall { get; init; }
    public List<SitePathFact> Paths { get; init; } = [];

    /// <summary>Someone outside the local network can reach it, or a path of it.</summary>
    public bool IsOpen => IsEnabled && (Access.IsOpen || Paths.Exists(p => p.Access?.IsOpen == true));
    public string Address => Hostnames is [var first, ..] ? first : Name;
}

/// <param name="Ip">The address it listens on. Null for every address.</param>
public sealed record PublishedPortFact(IPAddress? Ip, int Public, int Private, string Protocol);

public sealed record ContainerNetworkFact(string Name, IPAddress? Ip);

/// <summary>
/// Containers are not devices: they are made again with every update, and would flood the inventory. Only one with an address of its
/// own on the LAN is one as well, because others see it there.
/// </summary>
public sealed record ContainerFact(string Name)
{
    public string? Image { get; init; }

    /// <summary>The same content has the same one everywhere. Null when the source is too old to say.</summary>
    public string? ImageId { get; init; }
    public string? State { get; init; }
    public bool IsUnhealthy { get; init; }
    public string? Stack { get; init; }

    /// <summary>What Compose or Swarm calls it. Several containers can be the same service.</summary>
    public string? Service { get; init; }
    public string? NetworkMode { get; init; }
    public List<PublishedPortFact> Ports { get; init; } = [];
    public List<ContainerNetworkFact> Networks { get; init; } = [];
    public bool IsRunning => State == "running";
}

/// <summary>A container engine and what is on it.</summary>
/// <param name="Key">The source's own id for it.</param>
public sealed record ContainerHostFact(string Key)
{
    public string Name { get; init; } = "";

    /// <summary>Where the source reaches it, when that is over the network.</summary>
    public string? Address { get; init; }
    public string? Engine { get; init; }

    /// <summary>Why its containers could not be read. Then <see cref="Containers"/> says nothing.</summary>
    public string? Problem { get; init; }
    public List<ContainerFact> Containers { get; init; } = [];
}

/// <summary>What a source last said about a site. Only that source writes it.</summary>
public sealed class Site
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SourceId { get; init; }
    public string Key { get; init; } = "";
    public SiteFact Facts { get; set; } = new("");
    public DateTimeOffset FirstSeenAt { get; init; }
    public DateTimeOffset LastSeenAt { get; set; }

    /// <summary>What is worth remembering about a change.</summary>
    public static IEnumerable<string> Compare(SiteFact before, SiteFact after)
    {
        if (before.IsOpen != after.IsOpen)
            yield return after.IsOpen ? $"Can be reached from the internet now ({Words(after)})" : "Can't be reached from the internet any more";
        else if (Words(before) != Words(after))
            yield return $"Who gets in changed from {Words(before)} to {Words(after)}";
        if (before.SignIn != after.SignIn)
            yield return after.SignIn is null ? $"Visitors don't sign in with {before.SignIn} any more" : $"Visitors sign in with {after.SignIn} now";
        if (before.Firewall is not null && after.Firewall is null)
            yield return "Requests aren't inspected any more";
        if (Target(before) != Target(after))
            yield return $"It leads to {Target(after)} now, not to {Target(before)}";
        foreach (var path in after.Paths)
            if (before.Paths.Find(p => p.Path == path.Path) is not { } old)
                yield return $"{path.Path} leads to {path.Backend} now";
            else if (old.Backend != path.Backend)
                yield return $"{path.Path} leads to {path.Backend} now, not to {old.Backend}";
        foreach (var path in before.Paths.Where(p => !after.Paths.Exists(a => a.Path == p.Path)))
            yield return $"{path.Path} doesn't lead to {path.Backend} any more";

        static string Target(SiteFact site) => site.Backend ?? site.RedirectsTo ?? "nothing";
        static string Words(SiteFact site) => string.Join(", ", [site.Access.Name, .. site.Paths.Where(p => p.Access is not null).Select(p => $"{p.Path} {p.Access!.Name}")]);
    }
}

/// <summary>What a source last said about a container engine, and which device a person said it is.</summary>
public sealed class ContainerHost
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid SourceId { get; init; }
    public string Key { get; init; } = "";

    /// <summary>From the last time that it could be read.</summary>
    public ContainerHostFact Facts { get; set; } = new("");
    public DateTimeOffset FirstSeenAt { get; init; }

    /// <summary>Null when its containers were never read.</summary>
    public DateTimeOffset? LastSeenAt { get; set; }

    /// <summary>Why it can't be read now. What is known of it is from <see cref="LastSeenAt"/>.</summary>
    public string? Problem { get; set; }

    /// <summary>Since when complete snapshots have been without it. It is kept, because a person may have said which device it is.</summary>
    public DateTimeOffset? MissingSince { get; set; }

    /// <summary>What a container on it calls it in <see cref="DeviceFact.ParentKey"/>. It leads to the device that a person chose.</summary>
    public static string ParentKey(string key) => $"host/{key}";

    /// <summary>Entered by a person.</summary>
    public Guid? DeviceId { get; set; }
}

/// <summary>Where an address of a backend leads, as far as it is known.</summary>
/// <param name="How">How it is known, or why it isn't.</param>
public sealed record Destination(string Url, string How)
{
    public ContainerHost? Host { get; init; }
    public ContainerFact? Container { get; init; }

    /// <summary>How many containers of the same service answer.</summary>
    public int Copies { get; init; } = 1;
    public Device? Device { get; init; }

    /// <summary>The device is only known by an address, which can be out of date. Nobody said that it is this one.</summary>
    public bool IsByAddress { get; init; }
    public bool IsKnown => Container is not null || Device is not null;
}

/// <summary>
/// Follows sites to containers and devices. An address or a name proves nothing, so this only says what fits exactly one, says how
/// it knows, and stores nothing. It never looks up names on the network.
/// </summary>
public sealed class Exposures
{
    private readonly List<ContainerHost> _hosts;
    private readonly Dictionary<Guid, Device> _devices;
    private readonly ILookup<IPAddress, Device> _byAddress;

    public Exposures(IEnumerable<ContainerHost> hosts, IEnumerable<Device> devices)
    {
        _hosts = [.. hosts.Where(h => h.MissingSince is null)];
        _devices = devices.Where(d => d.Status != DeviceStatus.Retired).ToDictionary(d => d.Id);
        _byAddress = _devices.Values.SelectMany(d => d.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip).Distinct().Select(ip => (Ip: ip, Device: d))).ToLookup(x => x.Ip, x => x.Device);
    }

    /// <summary>The device of a container host: the one that a person chose, or else the only one with its address.</summary>
    public (Device Device, bool IsByAddress)? DeviceOf(ContainerHost host) =>
        host.DeviceId is { } id ? _devices.TryGetValue(id, out var entered) ? (entered, false) : null
        : Network.ParseAddress(host.Facts.Address) is { } ip && Only(ip) is { } found ? (found, true) : null;

    private Device? Only(IPAddress ip) => _byAddress[ip].Take(2).ToList() is [var only] ? only : null;

    public Destination Resolve(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Host == "")
            return new(url, "This address can't be read.");
        var name = uri.DnsSafeHost;
        if (uri.IsLoopback)
            return new(url, "This address means the proxy itself, or its container.");
        if (IPAddress.TryParse(name, out var ip))
            return ByAddress(url, ip, uri.Port);
        if (_hosts.Where(h => string.Equals(h.Facts.Address, name, StringComparison.OrdinalIgnoreCase)).ToList() is { Count: > 0 } named)
            return Published(url, named, null, uri.Port) ?? NotPublished(url, named, uri.Port);
        return ByName(url, name);
    }

    private Destination ByAddress(string url, IPAddress ip, int port)
    {
        var here = _hosts.Where(h => Network.ParseAddress(h.Facts.Address)?.Equals(ip) == true || DeviceOf(h)?.Device.Interfaces.Exists(i => i.Addresses.Exists(a => a.Ip.Equals(ip))) == true).ToList();
        if (here.Count > 0 && Published(url, here, ip, port) is { } published)
            return published;
        var own = All().Where(x => x.Container.Networks.Exists(n => ip.Equals(n.Ip))).ToList();
        if (own is [var (host, container)])
            return At(url, $"The container has this address in {container.Networks.First(n => ip.Equals(n.Ip)).Name}.", host, container);
        if (here.Count > 0)
            return NotPublished(url, here, port);
        if (own.Count > 1)
            return new(url, $"More than one container has this address in a network of its own: {Names(own)}.");
        return _byAddress[ip].ToList() switch
        {
            [var device] => new(url, "The device has this address.") { Device = device, IsByAddress = true },
            [] => new(url, "No device or container is known with this address."),
            var several => new(url, $"More than one device was seen with this address: {string.Join(", ", several.Select(d => d.Name).Order())}."),
        };
    }

    /// <summary>The container that publishes a port of its host.</summary>
    private Destination? Published(string url, List<ContainerHost> hosts, IPAddress? ip, int port)
    {
        var found = All().Where(x => hosts.Contains(x.Host) && x.Container.Ports.Exists(p => p.Public == port && p.Protocol == "tcp" && Listens(p.Ip, ip))).ToList();
        return found switch
        {
            [] => null,
            [var (host, container)] => At(url, $"The container publishes port {port} of {host.Facts.Name}.{Sharing(host, container)}", host, container),
            _ => new(url, $"More than one container publishes port {port}: {Names(found)}."),
        };

        // Such as programs behind a VPN: they answer on a port that another container publishes.
        static string Sharing(ContainerHost host, ContainerFact container) =>
            host.Facts.Containers.Where(c => c.NetworkMode == "container:" + container.Name).Select(c => c.Name).ToList() is { Count: > 0 } others ? $" It may be {string.Join(" or ", others)} that answers, which uses its network." : "";

        static bool Listens(IPAddress? own, IPAddress? asked) => own is null || (asked is null ? !IPAddress.IsLoopback(own) : own.Equals(asked));
    }

    private Destination NotPublished(string url, List<ContainerHost> hosts, int port)
    {
        var sharing = All().Where(x => hosts.Contains(x.Host) && x.Container is { NetworkMode: "host", IsRunning: true }).ToList();
        var how = $"No container on {string.Join(", ", hosts.Select(h => h.Facts.Name))} publishes port {port}" + (sharing.Count > 0 ? $". It may be one that uses the network of its host: {Names(sharing)}." : ", so it may be a program on the device itself.");
        var device = hosts is [var only] ? DeviceOf(only) : null;
        return new(url, how) { Host = hosts is [var one] ? one : null, Device = device?.Device, IsByAddress = device?.IsByAddress ?? false };
    }

    /// <summary>Containers find each other by the name of the container or its service, on their own host.</summary>
    private Destination ByName(string url, string name)
    {
        bool Is(string? other) => string.Equals(other, name, StringComparison.OrdinalIgnoreCase);
        var found = All().Where(x => Is(x.Container.Name)).ToList();
        if (found.Count == 0)
            found = [.. All().Where(x => Is(x.Container.Service))];
        if (found.Count == 0)
            return new(url, name.Contains('.') ? "Nexus doesn't look up names, so it isn't known where this leads. An address of a device or container would be." : "No container with this name is known.");
        if (found.DistinctBy(x => (x.Host.Id, x.Container.Stack, x.Container.Service, x.Container.Service is null ? x.Container.Name : "")).Count() > 1)
            return new(url, $"More than one container answers to this name: {Names(found)}.");
        var (host, container) = found.Find(x => x.Container.IsRunning) is { Container: not null } running ? running : found[0];
        return At(url, "The only container that is known by this name.", host, container) with { Copies = found.Count };
    }

    private Destination At(string url, string how, ContainerHost host, ContainerFact container)
    {
        var device = DeviceOf(host);
        return new(url, how) { Host = host, Container = container, Device = device?.Device, IsByAddress = device?.IsByAddress ?? false };
    }

    private IEnumerable<(ContainerHost Host, ContainerFact Container)> All() => _hosts.SelectMany(h => h.Facts.Containers.Select(c => (h, c)));

    private static string Names(List<(ContainerHost Host, ContainerFact Container)> all) =>
        string.Join(", ", all.Take(4).Select(x => $"{x.Container.Name} on {x.Host.Facts.Name}")) + (all.Count > 4 ? $" and {all.Count - 4} more" : "");
}
