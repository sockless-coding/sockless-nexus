using System.Net;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.IntelAmt;

/// <summary>
/// WS-Management to Intel AMT. The messages follow go-wsman-messages of Intel (Apache 2.0) and the answers that were recorded there.
/// The password itself never leaves Nexus: AMT asks for a digest of it.
/// </summary>
internal sealed class AmtSession : IDisposable
{
    internal const string InTheClear = "clear";
    internal const string Cim = "http://schemas.dmtf.org/wbem/wscim/1/cim-schema/2/", Amt = "http://intel.com/wbem/wscim/1/amt-schema/1/";
    internal static readonly XNamespace Soap = "http://www.w3.org/2003/05/soap-envelope", Addressing = "http://schemas.xmlsoap.org/ws/2004/08/addressing", Wsman = "http://schemas.dmtf.org/wbem/wsman/1/wsman.xsd";
    private static readonly XNamespace Enumeration = "http://schemas.xmlsoap.org/ws/2004/09/enumeration";
    private const int MaxPulls = 50;

    private readonly PinnedHttp _http;
    private int _message;

    /// <exception cref="SourceException">It has no HTTPS, and nobody allowed that. Nothing was sent.</exception>
    public AmtSession(SourceConnection connection)
    {
        if (!PinnedHttp.IsEncrypted(connection.Address) && connection[InTheClear] != "true")
            throw new SourceException("Its address has no encryption. Allow using it without, on the page to edit this source. Nothing was sent.");
        _http = new(connection.Address, connection.Pin, new NetworkCredential(connection["user"], connection["password"]));
    }

    public void Dispose() => _http.Dispose();

    /// <summary>Everything of one class. This only reads.</summary>
    public async Task<List<XElement>> ReadAsync(string schema, string name, CancellationToken ct)
    {
        var context = (await SendAsync($"{Enumeration.NamespaceName}/Enumerate", schema + name, new(Enumeration + "Enumerate"), ct)).Text("EnumerationContext") ?? throw Strange();
        List<XElement> found = [];
        for (var i = 0; i < MaxPulls; i++)
        {
            var answer = await SendAsync($"{Enumeration.NamespaceName}/Pull", schema + name,
                new(Enumeration + "Pull", new XElement(Enumeration + "EnumerationContext", context), new XElement(Enumeration + "MaxElements", 999), new XElement(Enumeration + "MaxCharacters", 99999)), ct);
            found.AddRange(answer.Descendants().Where(e => e.Name.LocalName == "Items").Elements());
            if (answer.Descendants().Any(e => e.Name.LocalName == "EndOfSequence") || answer.Text("EnumerationContext") is not { } next)
                return found;
            context = next;
        }
        throw new SourceException("Its list doesn't end.");
    }

    /// <returns>The body of the answer.</returns>
    public async Task<XElement> SendAsync(string action, string resource, XElement body, CancellationToken ct)
    {
        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "a", Addressing.NamespaceName), new XAttribute(XNamespace.Xmlns + "w", Wsman.NamespaceName),
            new XElement(Soap + "Header",
                new XElement(Addressing + "Action", action), new XElement(Addressing + "To", "/wsman"), new XElement(Wsman + "ResourceURI", resource), new XElement(Addressing + "MessageID", _message++),
                new XElement(Addressing + "ReplyTo", new XElement(Addressing + "Address", Addressing.NamespaceName + "/role/anonymous")), new XElement(Wsman + "OperationTimeout", "PT60S")),
            new XElement(Soap + "Body", body));
        using var request = new HttpRequestMessage(HttpMethod.Post, "wsman")
        {
            Content = new StringContent("""<?xml version="1.0" encoding="utf-8"?>""" + envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "application/soap+xml"),
        };
        try
        {
            using var reader = XmlReader.Create(new MemoryStream(await _http.SendForBytesAsync(request, ct)), new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader).Root?.Element(Soap + "Body") ?? throw Strange();
        }
        catch (XmlException e)
        {
            throw Strange(e);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.Unauthorized)
        {
            throw new SourceException("It refused the user or password.", e);
        }
        catch (HttpStatusException e) when (e.Status == HttpStatusCode.NotFound)
        {
            throw Strange(e);
        }
    }

    private static SourceException Strange(Exception? inner = null) => new("It doesn't answer like Intel AMT. Is this the right address and port?", inner);

    /// <summary>Which computer this is. It is the system id that the computer itself knows too, as the bytes of SMBIOS.</summary>
    public async Task<Guid?> ReadIdAsync(CancellationToken ct) =>
        (await ReadAsync(Cim, "CIM_ComputerSystemPackage", ct)).Select(p => p.Text("PlatformGUID")).FirstOrDefault(t => t is not null) is { Length: 32 } text && text.All(char.IsAsciiHexDigit)
            && new Guid(Convert.FromHexString(text)) is var id && Identity.IsReal(id) ? id : null;

    public static string KeyOf(Guid id) => $"system/{id}";

    public async Task<string?> ReadVersionAsync(CancellationToken ct) => (await ReadAsync(Cim, "CIM_SoftwareIdentity", ct)).FirstOrDefault(s => s.Text("InstanceID") == "AMT")?.Text("VersionString");

    /// <param name="Can">What it can be asked for now, by the numbers of <see cref="AmtPower"/>. Empty when it doesn't say.</param>
    public sealed record PowerState(int? Now, List<int> Can)
    {
        /// <summary>Null when it is something else, such as asleep.</summary>
        public bool? IsOn => Now switch { AmtPower.On => true, 6 or 7 or AmtPower.Off or 9 or 12 or 13 => false, _ => null };
        public bool IsAsleep => Now is 3 or 4;
    }

    public async Task<PowerState> ReadPowerAsync(CancellationToken ct)
    {
        var state = (await ReadAsync(Cim, "CIM_AssociatedPowerManagementService", ct)).FirstOrDefault() ?? throw new SourceException("It doesn't say whether the computer is on.");
        return new(int.TryParse(state.Text("PowerState"), out var now) ? now : null, [.. state.Elements().Where(e => e.Name.LocalName == "AvailableRequestedPowerStates").Select(e => int.TryParse(e.Value, out var can) ? can : 0)]);
    }
}

/// <summary>The numbers of DMTF for power, as far as Nexus uses them.</summary>
internal static class AmtPower
{
    public const int On = 2, Off = 8, Reset = 10;
}

internal static class AmtXml
{
    extension(XElement xml)
    {
        /// <summary>The first one with this name, without a namespace: that is another one for each class.</summary>
        public string? Text(string name) => xml.Descendants().FirstOrDefault(e => e.Name.LocalName == name && !e.HasElements)?.Value.OrNull();
    }
}
