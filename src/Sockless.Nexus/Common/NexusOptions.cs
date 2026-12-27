using System.ComponentModel.DataAnnotations;

namespace Sockless.Nexus.Common;

public sealed class NexusOptions
{
    /// <summary>Needed once, to create the first Admin. Ignored as soon as a user exists.</summary>
    public string SetupCode { get; set; } = "";

    /// <summary>Data Protection keys. Losing them signs everyone out and makes stored secrets unreadable.</summary>
    [Required]
    public string KeysPath { get; set; } = "";

    /// <summary>
    /// Networks a reverse proxy may forward the scheme and client address from. Nothing may be decided from that address:
    /// with these defaults anyone on the LAN can make one up.
    /// </summary>
    public List<string> TrustedProxies { get; set; } = ["10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16"];
}
