using System.Xml;
using System.Xml.Linq;
using Renci.SshNet;
using Renci.SshNet.Common;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;

namespace Sockless.Nexus.Integrations.Juniper;

/// <summary>One NETCONF session with a Junos device.</summary>
public sealed class JunosSession : IDisposable
{
    public const string OldAlgorithms = "oldAlgorithms";
    private static readonly XNamespace Netconf = "urn:ietf:params:xml:ns:netconf:base:1.0";
    private readonly NetConfClient _client;

    private JunosSession(NetConfClient client) => _client = client;

    /// <param name="patience">In seconds, for one answer. An old switch needs a while to commit.</param>
    public static async Task<JunosSession> OpenAsync(SourceConnection connection, CancellationToken ct, int patience = 60) =>
        new(await PinnedSsh.ConnectAsync(connection, connection[OldAlgorithms] == "true", info => new NetConfClient(info) { OperationTimeout = TimeSpan.FromSeconds(patience) }, ct));

    /// <summary>What the device said it can do when the session started.</summary>
    public IEnumerable<string> Capabilities => _client.ServerCapabilities.GetElementsByTagName("capability", "*").Cast<XmlNode>().Select(n => n.InnerText.Trim());

    /// <summary>Asks one thing. The answer comes without namespaces, because Junos puts its version in them.</summary>
    /// <exception cref="JunosException">The device refused.</exception>
    public async Task<XElement> AskAsync(XElement operation, CancellationToken ct)
    {
        var rpc = new XmlDocument();
        using (var reader = new XElement(Netconf + "rpc", new XAttribute("message-id", "0"), InNetconf(operation)).CreateReader())
            rpc.Load(reader);
        XElement reply;
        try
        {
            using var answer = new XmlNodeReader(await Task.Run(() => _client.SendReceiveRpc(rpc), ct));
            reply = Plain(XElement.Load(answer));
        }
        catch (Exception e) when (e is SshException or ObjectDisposedException or XmlException)
        {
            throw new SourceException($"The session was lost: {e.Message}", e);
        }
        if (reply.Descendants("rpc-error").FirstOrDefault(e => e.Element("error-severity")?.Value.Trim() != "warning") is { } error)
            throw new JunosException(error.Element("error-message")?.Value.Trim().OrNull() ?? "It refused, without saying why.");
        return reply;
    }

    public Task<XElement> AskAsync(string operation, CancellationToken ct) => AskAsync(new XElement(operation), ct);

    private static XElement InNetconf(XElement element) =>
        new(Netconf + element.Name.LocalName, element.Attributes(), element.Nodes().Select(n => n is XElement child ? InNetconf(child) : n));

    private static XElement Plain(XElement element) =>
        new(element.Name.LocalName, element.Attributes().Where(a => !a.IsNamespaceDeclaration).DistinctBy(a => a.Name.LocalName).Select(a => new XAttribute(a.Name.LocalName, a.Value)), element.Nodes().Select(n => n is XElement child ? Plain(child) : n));

    public void Dispose() => _client.Dispose();
}

public sealed class JunosException(string message) : SourceException($"It answered: {message}");
