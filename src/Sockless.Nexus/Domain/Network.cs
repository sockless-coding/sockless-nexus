using System.Net;

namespace Sockless.Nexus.Domain;

/// <summary>An address range, usually one VLAN, or a VLAN of which no range is known. It has at least one of the two. Which addresses
/// belong to it follows from the range and isn't stored.</summary>
public sealed class Network
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; set; } = "";

    /// <summary>Null when only its VLAN is known: switches don't know which addresses are used in it.</summary>
    public IPNetwork? Prefix { get; set; }
    public int? VlanId { get; set; }
    public IPAddress? Gateway { get; set; }
    public string? Notes { get; set; }
    public Guid? SourceId { get; set; }

    public bool Contains(IPAddress ip) => Prefix is { } prefix && prefix.Contains(ip);

    public object Snapshot() => new { Name, Prefix = Prefix?.ToString(), VlanId, Gateway = Gateway?.ToString(), Notes };

    /// <summary>Accepts a range such as 192.0.2.0/24. An address inside it, such as 192.0.2.1/24, means the same range.</summary>
    public static IPNetwork? ParsePrefix(string? text)
    {
        if (text?.Trim().Split('/') is not [var address, var length] || !IPAddress.TryParse(address, out var ip) || !int.TryParse(length, out var bits))
            return null;
        var bytes = ip.GetAddressBytes();
        if (bits < 0 || bits > bytes.Length * 8)
            return null;
        for (var i = 0; i < bytes.Length; i++)
            bytes[i] &= (byte)(0xff << Math.Clamp((i + 1) * 8 - bits, 0, 8));
        return new IPNetwork(new IPAddress(bytes), bits);
    }

    /// <summary>Stricter than .NET, which reads "10" as 0.0.0.10.</summary>
    public static IPAddress? ParseAddress(string? text) =>
        text?.Trim() is { } trimmed && (trimmed.Contains(':') || trimmed.Count(c => c == '.') == 3) && IPAddress.TryParse(trimmed, out var ip) ? ip : null;

    /// <summary>For sorting addresses the way people read them.</summary>
    public static UInt128 SortKey(IPAddress ip)
    {
        UInt128 key = 0;
        foreach (var b in ip.GetAddressBytes())
            key = key << 8 | b;
        return key;
    }
}
