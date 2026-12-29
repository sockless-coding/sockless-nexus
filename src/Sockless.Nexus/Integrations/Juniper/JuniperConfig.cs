using System.Xml.Linq;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Juniper;

/// <summary>The active configuration of a Junos device as text, the way "show configuration" gives it.</summary>
public sealed class JuniperConfig : IConfigReader
{
    public SourceKind Kind => SourceKind.Juniper;
    public ConfigFormat Format => ConfigFormat.Junos;
    public string Extension => "conf";
    public string[] Steps =>
    [
        "The class read-only can't see the configuration. Make one that can: set system login class nexus-backup permissions [ view view-configuration secret ]",
        "Give it to the user of Nexus: set system login user nexus class nexus-backup. When changes are allowed here, add view-configuration and secret to the class that it has instead.",
        "Without secret, a copy lacks the passwords, and they have to be entered again after putting it back.",
    ];
    public string Restore => "On the switch, in configuration mode: load override terminal, paste the text, then commit confirmed.";

    public async Task<string> ReadAsync(SourceConnection connection, CancellationToken ct)
    {
        using var session = await JunosSession.OpenAsync(connection, ct);
        var reply = await session.AskAsync(new XElement("get-configuration", new XAttribute("format", "text"), new XAttribute("database", "committed")), ct);
        return reply.Descendants("configuration-text").FirstOrDefault()?.Value.Trim('\n').OrNull() is { } text ? text + "\n"
            : throw new SourceException("It gave no configuration. Its user may lack the permission view-configuration.");
    }
}
