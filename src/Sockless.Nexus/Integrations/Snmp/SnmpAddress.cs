using System.Net;
using System.Net.Sockets;
using Sockless.Nexus.Common.Collection;

namespace Sockless.Nexus.Integrations.Snmp;

/// <summary>The address of something that is read over SNMP, such as snmp://switch.example.com:161/.</summary>
public static class SnmpAddress
{
    public static string? Parse(string text)
    {
        text = text.Trim();
        if (!text.Contains("://"))
            text = "snmp://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri is { Scheme: "snmp", UserInfo: "" } && uri.Host != "" ? $"snmp://{uri.Host}:{(uri.Port > 0 ? uri.Port : 161)}/" : null;
    }

    public static async Task<IPEndPoint> ResolveAsync(string address, CancellationToken ct)
    {
        var uri = new Uri(address);
        try
        {
            if (await Dns.GetHostAddressesAsync(uri.IdnHost, ct) is [var first, ..])
                return new(first, uri.Port);
        }
        catch (SocketException e)
        {
            throw new SourceException($"Its name can't be resolved: {e.Message}", e);
        }
        throw new SourceException("Its name has no address.");
    }
}
