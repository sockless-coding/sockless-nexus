using System.Net.NetworkInformation;

namespace Sockless.Nexus.Domain;

public static class MacAddress
{
    /// <summary>Accepts the usual notations: colons, dashes, dots or nothing between the digits.</summary>
    public static PhysicalAddress? Parse(string? text)
    {
        if (text is null)
            return null;
        var digits = string.Concat(text.Where(c => c is not (':' or '-' or '.' or ' ')));
        return digits.Length == 12 && digits.All(char.IsAsciiHexDigit) ? new PhysicalAddress(Convert.FromHexString(digits)) : null;
    }

    public static string Format(PhysicalAddress mac) => string.Join(':', mac.GetAddressBytes().Select(b => b.ToString("x2")));

    /// <summary>Made up by software instead of given by a manufacturer: phones that hide themselves, and also some virtual machines.</summary>
    public static bool IsLocal(PhysicalAddress mac) => (mac.GetAddressBytes()[0] & 2) != 0;

    /// <summary>Addresses that several devices use or none: broadcast, multicast, all zeros, and VRRP/CARP.</summary>
    public static bool IsShared(PhysicalAddress mac)
    {
        var bytes = mac.GetAddressBytes();
        return (bytes[0] & 1) != 0 || bytes.All(b => b == 0) || bytes is [0, 0, 0x5e, 0, 1 or 2, _];
    }
}
