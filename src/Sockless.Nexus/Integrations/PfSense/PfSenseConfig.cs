using System.Text;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.PfSense;

/// <summary>The configuration file of pfSense, as its own page for backups gives it.</summary>
public sealed class PfSenseConfig : IConfigReader
{
    public SourceKind Kind => SourceKind.PfSense;
    public ConfigFormat Format => ConfigFormat.PfSense;
    public string Extension => "xml";
    public string[] Steps =>
    [
        "Nothing has to be set up on the firewall: the access that Nexus has already is enough.",
        "The file holds everything on the firewall, also password hashes, VPN keys and private keys of certificates. Without backups, those never leave it.",
    ];
    public string Restore => "On the firewall: Diagnostics, Backup & Restore, Restore Backup. It restarts after that.";

    public async Task<string> ReadAsync(SourceConnection connection, CancellationToken ct)
    {
        using var ssh = await PinnedSsh.ConnectAsync(connection, allowOldAlgorithms: false, ct);
        var answer = await PfSenseScripts.RunAsync(ssh, "config", null, ct);
        return Encoding.UTF8.GetString(Convert.FromBase64String(answer.Text("config") ?? throw new SourceException("It gave no configuration.")));
    }
}
