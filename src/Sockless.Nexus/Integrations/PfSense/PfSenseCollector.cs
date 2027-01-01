using System.Net;
using System.Net.NetworkInformation;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.PfSense;

/// <summary>Interfaces, leases, reservations and the ARP table of pfSense, over SSH and through its own PHP functions.</summary>
public sealed class PfSenseCollector : ICollector
{
    public SourceKind Kind => SourceKind.PfSense;
    public string Label => "pfSense";
    public string AddressHint => "fw.example.com, or fw.example.com:2222 when SSH has another port.";
    public bool UsesSshKey => true;
    public string[] Steps =>
    [
        "Turn on SSH (System, Advanced, Admin Access) with Public Key Only. Allow it only from the address of Nexus.",
        "Create a user for Nexus only, with the privilege \"User - System: Shell account access\". Its public key follows after saving this form.",
        "Install the package sudo. Let that user run /usr/local/bin/php as root, without a password.",
        "Know what that means: whoever has this key can do anything on the firewall. Nexus only reads until you turn on changes.",
    ];
    public SourceField[] Fields => [new("user", "User", "The one made for Nexus")];

    public string? ParseAddress(string text) => PinnedSsh.ParseAddress(text);

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var ssh = await PinnedSsh.ConnectAsync(connection, allowOldAlgorithms: false, ct);
        var answer = await PfSenseScripts.RunAsync(ssh, "read", null, ct);
        var now = DateTimeOffset.UtcNow;
        var snapshot = FirewallFacts.Read(answer, now);
        var at = snapshot.Devices.FindIndex(d => d.Key == FirewallFacts.Firewall);
        snapshot.Devices[at] = snapshot.Devices[at] with { Updates = Updates(answer, now) };
        return snapshot;
    }

    /// <summary>After this long, "nothing new" says little.</summary>
    private static readonly TimeSpan StaysTrue = TimeSpan.FromDays(7);

    /// <summary>What pfSense found when it last looked. Nexus never makes it look, because that can change the firewall.</summary>
    public static UpdatesFact Updates(JsonElement answer, DateTimeOffset now)
    {
        const string look = "Nexus only reads what pfSense found itself. It looks when somebody opens its dashboard.";
        if (answer.Field("updates") is not { ValueKind: JsonValueKind.Object } found || found.Number("at") is not (> 0 and < 100_000_000_000 and var seconds))
            return new(UpdateAnswer.NotTold, []) { Reason = "It hasn't looked for a new version since it started. " + look };
        var at = DateTimeOffset.FromUnixTimeSeconds(seconds);
        var (installed, available) = (answer.Text("version"), found.Text("version"));
        return found.Text("result") switch
        {
            // The installed one is "2.7.2-RELEASE" and the new one "2.8.1". The same number means that it was installed since.
            "2" when available is { Length: <= 50 } && installed?.Split('-')[0] != available => new(UpdateAnswer.Known, [new(answer.Text("product") ?? "pfSense", installed, available)]) { CheckedAt = at },
            "0" when now - at <= StaysTrue => new(UpdateAnswer.Known, []) { CheckedAt = at },
            "0" => new(UpdateAnswer.NotTold, []) { CheckedAt = at, Reason = "It found nothing new, but that was a while ago. " + look },
            _ => new(UpdateAnswer.NotTold, []) { CheckedAt = at, Reason = "What it found last doesn't count any more. " + look },
        };
    }
}

/// <summary>From what a firewall says about itself and its neighbours to facts. Shared by firewalls of any make that answer in this form.</summary>
public static class FirewallFacts
{
    /// <summary>The key of the firewall itself.</summary>
    public const string Firewall = "firewall";

    public static Snapshot Read(JsonElement answer, DateTimeOffset now)
    {
        var snapshot = new Snapshot();
        snapshot.Problems.AddRange(answer.Items("problems").Select(p => p.GetString() ?? ""));

        List<InterfaceFact> own = [];
        foreach (var item in answer.Items("interfaces").OrderBy(i => i.Number("vlan") is not null)) // the physical one first
        {
            List<AddressFact> addresses = [];
            foreach (var (field, bits) in (ValueTuple<string, string>[])[("ip", "bits"), ("ip6", "bits6")])
                if (Network.ParseAddress(item.Text(field)) is { IsIPv6LinkLocal: false } ip)
                {
                    addresses.Add(new(ip, item.Flag("upstream") ? Assignment.Unknown : Assignment.Static, now));
                    if (item.Number(bits) is { } length && length < (ip.GetAddressBytes().Length * 8) - 1 && Network.ParsePrefix($"{ip}/{length}") is { } prefix)
                        snapshot.Networks.Add(new(prefix, item.Text("name") ?? prefix.ToString()) { VlanId = (int?)item.Number("vlan"), Gateway = item.Flag("upstream") ? null : ip, Pools = field == "ip" ? Pools(item, prefix) : null });
                }
            own.Add(new($"{item.Text("name")} ({item.Text("device")})") { Mac = MacAddress.Parse(item.Text("mac")), Kind = item.Number("vlan") is null ? InterfaceKind.Physical : InterfaceKind.Virtual, Addresses = addresses, IsUpstream = item.Flag("upstream") && addresses.Count > 0 && !IsTunnel(item.Text("device")) });
        }
        snapshot.Devices.Add(new(Firewall) { IsWhole = true, Name = answer.Text("hostname"), Kind = DeviceKind.Router, Software = $"{answer.Text("product")} {answer.Text("version")}".Trim(), Interfaces = own });

        var ownMacs = own.Select(i => i.Mac).OfType<PhysicalAddress>().ToHashSet();
        var seen = new Dictionary<PhysicalAddress, (string? Name, List<AddressFact> Addresses)>();
        // The order decides what an address counts as: a reservation is also a lease, and a lease is also in the ARP table.
        Add("static", Assignment.Reservation, _ => null);
        Add("leases", Assignment.Lease, l => l.Number("since") is { } since ? DateTimeOffset.FromUnixTimeSeconds(since) : null);
        Add("arp", Assignment.Unknown, _ => now);
        foreach (var (mac, (name, addresses)) in seen)
            snapshot.Devices.Add(new("mac/" + MacAddress.Format(mac)) { Name = name, Interfaces = [new(null) { Mac = mac, Addresses = addresses }] });
        return snapshot;

        void Add(string list, Assignment assignment, Func<JsonElement, DateTimeOffset?> time)
        {
            foreach (var entry in answer.Items(list))
            {
                if (MacAddress.Parse(entry.Text("mac")) is not { } mac || ownMacs.Contains(mac) || MacAddress.IsShared(mac))
                    continue;
                var (name, addresses) = seen.GetValueOrDefault(mac, (null, []));
                if (Network.ParseAddress(entry.Text("ip")) is { } ip)
                {
                    var at = addresses.FindIndex(a => a.Ip.Equals(ip));
                    if (at < 0)
                        addresses.Add(new(ip, assignment, time(entry)));
                    else
                        addresses[at] = addresses[at] with { LastSeenAt = Later(addresses[at].LastSeenAt, time(entry)) };
                }
                seen[mac] = (name ?? entry.Text("hostname"), addresses);
            }
        }
    }

    /// <summary>A VPN has a gateway too, or an address that the firewall doesn't choose. The names come from FreeBSD and the packages.</summary>
    private static bool IsTunnel(string? device) => ((string[])["ovpn", "tun", "ipsec", "gif", "gre"]).Any(t => device?.StartsWith(t, StringComparison.Ordinal) == true);

    private static List<PoolFact> Pools(JsonElement item, IPNetwork within) =>
        [.. from pool in item.Items("pools") let first = Network.ParseAddress(pool.Text("from")) let last = Network.ParseAddress(pool.Text("to"))
            where first is not null && last is not null && within.Contains(first) && within.Contains(last) && Network.SortKey(first) <= Network.SortKey(last) select new PoolFact(first, last)];

    private static DateTimeOffset? Later(DateTimeOffset? a, DateTimeOffset? b) => a is null || b > a ? b : a;
}
