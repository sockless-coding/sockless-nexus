namespace Sockless.Nexus.Fakes;

/// <summary>
/// The web page of a made-up TP-Link Easy Smart switch. Written from what programs that read such pages expect, not recorded from a
/// real one. Like those, it answers 200 to everything, and shows its sign-in page to whoever isn't signed in.
/// </summary>
public sealed class FakeTpLink : FakeHttps
{
    public const string User = "admin", Password = "made up & 100%";
    private const string Cookie = "H_P_SSID";
    private string? _session;

    protected override bool HasCertificate => false;

    /// <summary>What the script of the sign-in page gets: 0 is fine, 6 is a switch without a password.</summary>
    public int Code { get; set; }
    public string SignInExtra { get; set; } = "";
    public string Model { get; set; } = "TL-SG105PE 9.0";

    /// <summary>Holds what would end the value for a careless reader.</summary>
    public string Name { get; set; } = "sw-desk; var max_port_num = 99; {\\'x\\'}";
    public bool UsesVlans { get; set; } = true;

    /// <summary>Someone else signs in when this page is asked for.</summary>
    public string? LosesSessionAt { get; set; }
    public Dictionary<string, string> Pages { get; } = [];
    public bool IsSignedIn => _session is not null;

    protected override async Task AnswerAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!.TrimStart('/');
        var cookie = context.Request.Cookies[Cookie];
        var code = Code;
        if (path == LosesSessionAt)
            _session = null;
        if (path == "logon.cgi" && context.Request.Method == "POST")
        {
            var form = await context.Request.ReadFormAsync();
            if (form["username"] != User || form["password"] != Password || form["logon"] != "Login")
                code = 1;
            else if (cookie is not null) // without one, it says nothing about it
                _session = cookie;
        }
        else if (path == "Logout.htm")
            _session = null;
        else if (_session is not null && _session == cookie)
        {
            await context.Response.WriteAsync(Pages.GetValueOrDefault(path) ?? Page(path));
            return;
        }
        if (cookie is null)
            context.Response.Headers.SetCookie = $"{Cookie}=made-up-{Guid.NewGuid():N}; Max-Age=600";
        await context.Response.WriteAsync($$"""
            <script>
            var logonInfo = new Array(
            {{code}},
            0,0);
            var g_Lan = 1;
            {{SignInExtra}}
            </script><FORM method="POST" name="submitForm" action="/logon.cgi"></FORM>
            """);
    }

    private string Page(string path) => $"<script>\n{path switch
    {
        "SystemInfoRpm.htm" => $"var info_ds = {{\ndescriStr:[\n\"{Name.Replace("\"", "\\\"", StringComparison.Ordinal)}\"\n],\nmacStr:[\n\"00:00:5E:00:53:40\"\n],\nipStr:[\n\"192.0.2.8\"\n],\nfirmwareStr:[\n\"1.0.0 Build 20000101 Rel.1\"\n],\nhardwareStr:[\n\"{Model}\"\n]\n}};\nvar tip = \"\";",
        "PortSettingRpm.htm" => "var max_port_num = 5;\nvar port_middle_num  = 16;\nvar all_info = {\nstate:[1,1,0,1,1,0,0],\ntrunk_info:[0,0,0,0,0,0,0],\nspd_cfg:[1,1,1,1,1,0,0],\nspd_act:[6,5,0,0,6,0,0],\nfc_cfg:[0,0,0,0,0,0,0],\nfc_act:[0,0,0,0,0,0,0]\n};\nvar tip = \"\";",
        "Vlan8021QRpm.htm" => $"var qvlan_ds = {{\nstate:{(UsesVlans ? 1 : 0)},\nportNum:5,\nvids:[\n1,20,30\n],\ncount:3,\nmaxVids:32,\nnames:[\n'Default','IoT',''\n],\ntagMbrs:[\n0x0,0x11,0x10\n],\nuntagMbrs:[\n0x1d,0x2,0x0\n],\nlagIds:[0,0,0,0,0]\n}};var tip = \"\";",
        "Vlan8021QPvidRpm.htm" => "var pvid_ds = {\nstate:1,\nportNum:5,\nvids:[\n1,20,30\n],\ncount:3,\nmbrs:[\n0x1d,0x13,0x10\n],\npvids:[\n1,20,1,1,1\n]\n};var tip = \"\";",
        "PoeConfigRpm.htm" => "var poe_port_num = 4;\nvar portConfig = {\nstate:[1,1,0,1],\npriority:[2,2,2,2],\npowerlimit:[330,330,330,330],\npower:[52,0,0,0],\ncurrent:[97,0,0,0],\nvoltage:[536,0,0,0],\npdclass:[154,0,0,0],\npowerstatus:[2,0,0,3]\n};\nvar globalConfig = {\nsystem_power_limit:650\n};",
        _ => "",
    }}\n</script><body></body>";
}
