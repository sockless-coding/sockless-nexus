using System.Collections.Frozen;
using System.IO.Compression;
using System.Net.NetworkInformation;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>Who made a network interface, from the list of the IEEE that comes with the app. It says little about who made the device around it.</summary>
public static class Manufacturers
{
    private static readonly Lazy<FrozenDictionary<string, string>> Names = new(() =>
    {
        using var file = typeof(Manufacturers).Assembly.GetManifestResourceStream("Sockless.Nexus.Data.manufacturers.txt.gz")!;
        using var reader = new StreamReader(new GZipStream(file, CompressionMode.Decompress));
        var names = new Dictionary<string, string>();
        while (reader.ReadLine() is { } line)
            names[line[..line.IndexOf('\t')]] = line[(line.IndexOf('\t') + 1)..];
        return names.ToFrozenDictionary();
    });

    /// <summary>Null for made-up addresses and unknown makers. The longest prefix wins: small makers share one.</summary>
    public static string? Find(PhysicalAddress? mac)
    {
        if (mac is null || MacAddress.IsLocal(mac))
            return null;
        var digits = mac.ToString();
        return Names.Value.GetValueOrDefault(digits[..9]) ?? Names.Value.GetValueOrDefault(digits[..7]) ?? Names.Value.GetValueOrDefault(digits[..6]);
    }
}
