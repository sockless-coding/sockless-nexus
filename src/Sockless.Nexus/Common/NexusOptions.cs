using System.ComponentModel.DataAnnotations;
using Sockless.Nexus.Domain;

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

    /// <summary>
    /// Fetch lists of known vulnerabilities from Debian, Ubuntu, Microsoft and CISA, and of the releases of systems. They are compared here: none of them hears what
    /// is installed, only which of their lists is asked for.
    /// </summary>
    public bool VulnerabilityFeeds { get; set; } = true;

    /// <summary>
    /// Whether an Admin needs two-factor sign-in to allow changes and to make them. Without it, their password is enough to change
    /// the network. The other checks stay.
    /// </summary>
    public bool ChangesNeedTwoFactor { get; set; } = true;

    public OidcOptions Oidc { get; set; } = new();
}

/// <summary>Sign-in through an OpenID Connect provider, next to local accounts. Off without an authority.</summary>
public sealed class OidcOptions
{
    public string Authority { get; set; } = "";
    public string ClientId { get; set; } = "";
    public string ClientSecret { get; set; } = "";

    /// <summary>What the provider is called on the sign-in page.</summary>
    public string Label { get; set; } = "single sign-on";
    public string Scopes { get; set; } = "openid profile";
    public string NameClaim { get; set; } = "preferred_username";

    /// <summary>The claim that lists groups or roles. Its values are compared with the three groups.</summary>
    public string RoleClaim { get; set; } = "groups";

    public bool IsOn => Authority != "";

    public bool IsValid => !IsOn || (Uri.TryCreate(Authority, UriKind.Absolute, out var uri) && (uri.Scheme == Uri.UriSchemeHttps || uri.IsLoopback)
        && ClientId != "" && NameClaim != "" && RoleClaim != "" && Groups.Length > 0);

    /// <summary>Which groups there give which role here.</summary>
    public string AdminGroup { get; set; } = "";
    public string OperatorGroup { get; set; } = "";
    public string ViewerGroup { get; set; } = "";

    public string[] Groups => [.. ((string[])[AdminGroup, OperatorGroup, ViewerGroup]).Where(g => g != "").Distinct()];

    /// <summary>The highest role any of the groups gives, or null for no access.</summary>
    public Role? RoleFor(IReadOnlyCollection<string> groups)
    {
        bool Has(string group) => group != "" && groups.Contains(group, StringComparer.Ordinal);
        return Has(AdminGroup) ? Role.Admin : Has(OperatorGroup) ? Role.Operator : Has(ViewerGroup) ? Role.Viewer : null;
    }
}
