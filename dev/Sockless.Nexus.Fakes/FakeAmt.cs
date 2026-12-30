using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Sockless.Nexus.Fakes;

/// <summary>
/// Answers like Intel AMT 12, in the form of the answers that Intel recorded for go-wsman-messages (Apache 2.0), with made-up values.
/// It asks for a digest of the password, like the real one, and checks it.
/// </summary>
public sealed partial class FakeAmt : FakeHttps
{
    public const string User = "nexus", Password = "made-up-password", Id = "11111111-2222-3333-4444-00005e005380";
    private const string Realm = "Digest:00000000000000000000000000000000", Nonce = "made-up-nonce", Enumeration = "http://schemas.xmlsoap.org/ws/2004/09/enumeration";

    public bool IsEncrypted { get; init; } = true;
    protected override bool HasCertificate => IsEncrypted;

    /// <summary>What it says for each class, one text for each item.</summary>
    public Dictionary<string, List<string>> Classes { get; } = new()
    {
        ["CIM_ComputerSystemPackage"] = [$"<h:PlatformGUID>{Convert.ToHexString(Guid.Parse(Id).ToByteArray())}</h:PlatformGUID>"],
        ["CIM_SoftwareIdentity"] = [Software("Flash", "12.0.1"), Software("AMT", "12.0.2"), Software("Sku", "16392")],
        ["CIM_Chassis"] = ["<h:Manufacturer>Example</h:Manufacturer><h:Model>MINI-PC</h:Model><h:SerialNumber>EXAMPLE0080</h:SerialNumber>"],
        ["CIM_BIOSElement"] = ["<h:Manufacturer>Example</h:Manufacturer><h:Version>1.23</h:Version>"],
        ["CIM_Chip"] = ["<h:Tag>CPU 0</h:Tag><h:Version>Example CPU 6C</h:Version>"],
        ["CIM_PhysicalMemory"] = ["<h:BankLabel>BANK 0</h:BankLabel><h:Capacity>17179869184</h:Capacity>", "<h:BankLabel>BANK 2</h:BankLabel><h:Capacity>17179869184</h:Capacity>"],
        ["AMT_GeneralSettings"] = ["<h:HostName>pve2</h:HostName>"],
        ["AMT_EthernetPortSettings"] =
        [
            "<h:LinkIsUp>true</h:LinkIsUp><h:IPAddress>192.0.2.80</h:IPAddress><h:MACAddress>00-00-5e-00-53-80</h:MACAddress><h:SharedMAC>true</h:SharedMAC>",
            "<h:LinkIsUp>false</h:LinkIsUp><h:MACAddress>00-00-00-00-00-00</h:MACAddress>",
        ],
    };

    /// <summary>Classes with a status of their own, such as 403 for a user with few rights.</summary>
    public Dictionary<string, int> Refused { get; } = [];
    public int Power { get; set; } = 2;
    public string ReturnValue { get; set; } = "0";

    /// <summary>Does what it is asked for, but the answer never arrives.</summary>
    public bool LosesAnswers { get; set; }

    /// <summary>What it was asked to do, by the number of DMTF.</summary>
    public List<int> Done { get; } = [];

    /// <summary>Everything that arrived, to look for the password in.</summary>
    public string Heard { get; private set; } = "";

    private static string Software(string name, string version) => $"<h:InstanceID>{name}</h:InstanceID><h:VersionString>{version}</h:VersionString>";

    protected override async Task AnswerAsync(HttpContext context)
    {
        var body = await new StreamReader(context.Request.Body).ReadToEndAsync();
        var authorization = context.Request.Headers.Authorization.ToString();
        Heard += authorization + body;
        if (context.Request.Path != "/wsman" || context.Request.Method != "POST")
            context.Response.StatusCode = 404;
        else if (!IsSigned(authorization))
        {
            context.Response.StatusCode = 401;
            context.Response.Headers.WWWAuthenticate = $"Digest realm=\"{Realm}\", nonce=\"{Nonce}\",stale=\"false\",qop=\"auth\"";
        }
        else
            await AnswerAsync(context, XDocument.Parse(body));
    }

    private async Task AnswerAsync(HttpContext context, XDocument message)
    {
        string? Value(string name) => message.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
        var (action, resource) = (Value("Action")!, message.Descendants().First(e => e.Name.LocalName == "ResourceURI").Value);
        var name = resource.Split('/')[^1];
        if (Refused.TryGetValue(name, out var status))
        {
            context.Response.StatusCode = status;
            return;
        }
        if (action.EndsWith("/RequestPowerStateChange", StringComparison.Ordinal))
        {
            var to = int.Parse(Value("PowerState")!, System.Globalization.CultureInfo.InvariantCulture);
            if (ReturnValue == "0")
            {
                Done.Add(to);
                Power = to == 8 ? 8 : 2;
            }
            if (LosesAnswers)
                context.Abort();
            else
                await SayAsync($"<g:RequestPowerStateChange_OUTPUT xmlns:g=\"{resource}\"><g:ReturnValue>{ReturnValue}</g:ReturnValue></g:RequestPowerStateChange_OUTPUT>");
            return;
        }

        var items = name == "CIM_AssociatedPowerManagementService"
            ? [string.Concat((Power == 2 ? (int[])[10, 8, 5, 12] : [2]).Select(s => $"<h:AvailableRequestedPowerStates>{s}</h:AvailableRequestedPowerStates>")) + $"<h:PowerState>{Power}</h:PowerState>"]
            : Classes.GetValueOrDefault(name);
        if (items is null)
            context.Response.StatusCode = 400;
        else if (action.EndsWith("/Enumerate", StringComparison.Ordinal))
            await SayAsync($"<g:EnumerateResponse xmlns:g=\"{Enumeration}\"><g:EnumerationContext>0</g:EnumerationContext></g:EnumerateResponse>");
        else
        {
            // One at a time, so that whoever reads it has to ask again.
            var at = int.Parse(Value("EnumerationContext")!, System.Globalization.CultureInfo.InvariantCulture);
            await SayAsync($"<g:PullResponse xmlns:g=\"{Enumeration}\" xmlns:h=\"{resource}\">{(at + 1 < items.Count ? $"<g:EnumerationContext>{at + 1}</g:EnumerationContext>" : "")}<g:Items><h:{name}>{items[at]}</h:{name}></g:Items>{(at + 1 < items.Count ? "" : "<g:EndOfSequence></g:EndOfSequence>")}</g:PullResponse>");
        }

        Task SayAsync(string answer) => context.Response.WriteAsync($"<?xml version=\"1.0\" encoding=\"UTF-8\"?><a:Envelope xmlns:a=\"http://www.w3.org/2003/05/soap-envelope\"><a:Header></a:Header><a:Body>{answer}</a:Body></a:Envelope>");
    }

    private static bool IsSigned(string authorization)
    {
        if (!authorization.StartsWith("Digest ", StringComparison.Ordinal))
            return false;
        var parts = Parts().Matches(authorization).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim('"'));
        string Part(string name) => parts.GetValueOrDefault(name, "");
#pragma warning disable CA5351 // AMT knows nothing better
        static string Hash(string text) => Convert.ToHexStringLower(MD5.HashData(Encoding.UTF8.GetBytes(text)));
#pragma warning restore CA5351
        return Part("username") == User && Part("nonce") == Nonce && Part("response") == Hash($"{Hash($"{User}:{Realm}:{Password}")}:{Nonce}:{Part("nc")}:{Part("cnonce")}:auth:{Hash("POST:/wsman")}");
    }

    [GeneratedRegex("""(\w+)=("[^"]*"|[^,\s]+)""")]
    private static partial Regex Parts();
}
