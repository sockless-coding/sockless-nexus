using System.Globalization;
using System.Net;
using System.Xml.Linq;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.IntelAmt;

/// <summary>A computer through Intel AMT (vPro), a small computer in its chipset that also answers when it is off.</summary>
public sealed class AmtCollector : ICollector
{
    public SourceKind Kind => SourceKind.IntelAmt;
    public string Label => "Computer with Intel AMT (vPro)";
    public string AddressHint => "pc.example.com. HTTPS and port 16993 are used when you enter nothing else. For one without HTTPS, put http:// in front (port 16992).";
    public string[] Steps =>
    [
        "AMT has to be set up on the computer, in its firmware menu (MEBx). Its own page then answers on port 16992 or 16993.",
        "On that page, add a user for Nexus under User Accounts, with only the right to see hardware information. The user admin works too, but can change everything.",
        "Use a password that you use nowhere else.",
        "AMT often has no HTTPS until somebody gives it a certificate. Then tick the box below, and keep it in a network that only you and Nexus reach.",
    ];
    public SourceField[] Fields =>
    [
        new(AmtSession.InTheClear, "Allow HTTP, without encryption", "Only for a computer without HTTPS. The password itself isn't sent, but whoever can record the traffic can try to guess it. They also see what Nexus reads, and could change what it asks for.", IsFlag: true),
        new("user", "User", "The one made for Nexus"), new("password", "Password", Secret: true),
    ];

    /// <summary>AMT never has HTTPS on this one.</summary>
    private static bool IsPlainPort(string text) => text.Split('/')[0].EndsWith(":16992", StringComparison.Ordinal);

    /// <summary>With HTTPS unless somebody writes http. A copied address of its web page works too.</summary>
    public string? ParseAddress(string text)
    {
        text = text.Trim();
        return PinnedHttp.ParseAnyAddress(text.Contains("://") ? text : (IsPlainPort(text) ? "http://" : "https://") + text, 16992, 16993) is { } address ? new Uri(address).GetLeftPart(UriPartial.Authority) + "/" : null;
    }

    public async Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct)
    {
        using var amt = new AmtSession(connection);
        // An address can be given to another computer, so it never says which one this is.
        var id = await amt.ReadIdAsync(ct) ?? throw new SourceException("It doesn't say its system id, so Nexus can't tell which computer it is.");
        var snapshot = new Snapshot();

        async Task<T?> TryAsync<T>(string what, Func<Task<T>> read)
        {
            try
            {
                return await read();
            }
            catch (HttpStatusException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
            {
                snapshot.Notes.Add($"{what}: its user may not read this, or this version doesn't have it.");
            }
            catch (SourceException e) when (e is not UntrustedSourceException)
            {
                snapshot.Problems.Add($"{what}: {e.Message}");
            }
            return default;
        }
        async Task<List<XElement>> ListAsync(string what, string schema, string name) => await TryAsync(what, () => amt.ReadAsync(schema, name, ct)) ?? [];

        var power = await TryAsync("Whether it is on", () => amt.ReadPowerAsync(ct));
        var version = await TryAsync("The version of AMT", () => amt.ReadVersionAsync(ct));
        var chassis = (await ListAsync("Model and serial number", AmtSession.Cim, "CIM_Chassis")).FirstOrDefault();
        var bios = (await ListAsync("The BIOS", AmtSession.Cim, "CIM_BIOSElement")).FirstOrDefault();
        var chip = (await ListAsync("The processor", AmtSession.Cim, "CIM_Chip")).FirstOrDefault(c => c.Text("Tag")?.StartsWith("CPU", StringComparison.Ordinal) == true);
        var memory = (await ListAsync("Memory", AmtSession.Cim, "CIM_PhysicalMemory")).Sum(m => long.TryParse(m.Text("Capacity"), CultureInfo.InvariantCulture, out var size) && size is > 0 and < 1L << 50 ? size : 0);
        var settings = (await ListAsync("Its name", AmtSession.Amt, "AMT_GeneralSettings")).FirstOrDefault();
        var ports = await ListAsync("Network ports", AmtSession.Amt, "AMT_EthernetPortSettings");
        var (maker, serial) = (Clean(chassis?.Text("Manufacturer")), Clean(chassis?.Text("SerialNumber")));

        snapshot.Devices.Add(new(AmtSession.KeyOf(id))
        {
            IsWhole = true, Kind = DeviceKind.Computer, Name = Clean(settings?.Text("HostName")), Manufacturer = maker, Model = Clean(chassis?.Text("Model")), SerialNumber = Serial.From(maker, serial)?.Number, SystemId = id,
            // It has no port of its own: it listens on one of the computer, mostly with the same address.
            Interfaces = [.. ports.Select(p => (Port: p, Mac: MacAddress.Parse(p.Text("MACAddress")))).Where(p => p.Mac is not null && !MacAddress.IsShared(p.Mac)).DistinctBy(p => p.Mac).Select((p, at) => new InterfaceFact(null)
            {
                Mac = p.Mac, SpareName = at == 0 ? "Port with Intel AMT" : $"Port with Intel AMT {at + 1}", Kind = InterfaceKind.Physical, IsUp = p.Port.Text("LinkIsUp") switch { "true" => true, "false" => false, _ => null },
                Addresses = Network.ParseAddress(p.Port.Text("IPAddress")) is { } ip && !ip.Equals(IPAddress.Any) ? [new(ip, LastSeenAt: DateTimeOffset.UtcNow)] : [],
            })],
            Hardware = new(Clean(chip?.Text("Version")), null, memory > 0 ? memory : null, []) { IsOn = power?.IsOn, Bios = Clean(bios?.Text("Version")), ManagementFirmware = Clean(version) is { } firmware ? "Intel AMT " + firmware : null },
        });
        return snapshot;
    }

    private static string? Clean(string? text) => string.Concat((text ?? "").Where(c => !char.IsControl(c) && !char.IsSurrogate(c))).Trim() switch { "" => null, { Length: > 200 } value => value[..200], var value => value };
}
