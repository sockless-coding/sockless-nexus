using System.Text;
using System.Text.Json.Nodes;

namespace Sockless.Nexus.Fakes;

/// <summary>Answers like the BMC of a server over Redfish. The names follow the schemas of DMTF, and everything in it is made up.</summary>
public sealed class FakeRedfish : FakeHttps
{
    public const string User = "nexus", Password = "made-up-password";
    public const string System = "/redfish/v1/Systems/1", Chassis = "/redfish/v1/Chassis/1", Manager = "/redfish/v1/Managers/1", Reset = System + "/Actions/ComputerSystem.Reset";

    /// <summary>What it answers for each path. Tests change it.</summary>
    public Dictionary<string, JsonNode> Pages { get; } = Build();

    /// <summary>Paths with a status of their own, such as 403 without a licence.</summary>
    public Dictionary<string, int> Refused { get; } = [];

    /// <summary>What it was asked to do, such as "ForceOff".</summary>
    public List<string> Done { get; } = [];

    /// <summary>It does what it is asked, but the connection breaks before it says so.</summary>
    public bool LosesAnswers { get; set; }

    protected override async Task AnswerAsync(HttpContext context)
    {
        var path = context.Request.Path.Value!.TrimEnd('/');
        if (path != "/redfish/v1" && context.Request.Headers.Authorization != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Password}")))
            context.Response.StatusCode = 401;
        else if (Refused.TryGetValue(path, out var status))
            context.Response.StatusCode = status;
        else if (context.Request.Method == "POST")
            await ResetAsync(context, path);
        else if (Pages.TryGetValue(path, out var page))
            await context.Response.WriteAsync(page.ToJsonString());
        else
            context.Response.StatusCode = 404;
    }

    private async Task ResetAsync(HttpContext context, string path)
    {
        var type = context.Request.ContentLength > 0 ? (string?)(await JsonNode.ParseAsync(context.Request.Body))?["ResetType"] : null;
        if (path != Reset || type is not ("On" or "ForceOn" or "ForceOff" or "ForceRestart"))
        {
            context.Response.StatusCode = path == Reset ? 400 : 404;
            return;
        }
        Done.Add(type);
        Pages[System]["PowerState"] = type == "ForceOff" ? "Off" : "On";
        if (LosesAnswers)
            context.Abort();
        else
            context.Response.StatusCode = 204;
    }

    private static Dictionary<string, JsonNode> Build()
    {
        var pages = new Dictionary<string, JsonNode>();
        void Add(string path, string json) => pages[path] = JsonNode.Parse(json)!;
        void List(string path, params string[] members) => pages[path] = new JsonObject { ["@odata.id"] = path, ["Members"] = new JsonArray([.. members.Select(m => new JsonObject { ["@odata.id"] = $"{path}/{m}" })]) };

        Add("/redfish/v1", """{ "RedfishVersion": "1.0.0", "Systems": { "@odata.id": "/redfish/v1/Systems" }, "Chassis": { "@odata.id": "/redfish/v1/Chassis" }, "Managers": { "@odata.id": "/redfish/v1/Managers" } }""");
        List("/redfish/v1/Systems", "1");
        Add(System, """
            {
              "Id": "1", "Manufacturer": "Example", "Model": "BOARD-X", "SerialNumber": "EXAMPLE0070", "UUID": "11111111-2222-3333-4444-00005e005370", "HostName": "", "PowerState": "On", "BiosVersion": "2.1",
              "Status": { "State": "Enabled", "Health": "Critical" },
              "ProcessorSummary": { "Count": 1, "LogicalProcessorCount": 16, "Model": "Example CPU 8C", "Status": { "State": "Enabled", "Health": "OK" } },
              "MemorySummary": { "TotalSystemMemoryGiB": 64, "Status": { "State": "Enabled", "Health": "OK" } },
              "EthernetInterfaces": { "@odata.id": "/redfish/v1/Systems/1/EthernetInterfaces" }, "Storage": { "@odata.id": "/redfish/v1/Systems/1/Storage" },
              "Actions": { "#ComputerSystem.Reset": { "target": "/redfish/v1/Systems/1/Actions/ComputerSystem.Reset", "ResetType@Redfish.AllowableValues": [ "On", "ForceOff", "GracefulShutdown", "ForceRestart" ] } },
              "Links": { "Chassis": [ { "@odata.id": "/redfish/v1/Chassis/1" } ], "ManagedBy": [ { "@odata.id": "/redfish/v1/Managers/1" } ] }
            }
            """);
        List(System + "/EthernetInterfaces", "1", "2");
        Add(System + "/EthernetInterfaces/1", """{ "Id": "1", "Name": "Ethernet Interface", "MACAddress": "00:00:5E:00:53:71", "SpeedMbps": 1000, "LinkStatus": "LinkUp" }""");
        Add(System + "/EthernetInterfaces/2", """{ "Id": "2", "Name": "Ethernet Interface", "PermanentMACAddress": "00:00:5E:00:53:72", "MACAddress": "00:00:5E:00:53:71", "SpeedMbps": null, "LinkStatus": null }""");
        List(System + "/Storage", "A");
        Add(System + "/Storage/A", """{ "Id": "A", "Drives": [ { "@odata.id": "/redfish/v1/Chassis/1/Drives/0" }, { "@odata.id": "/redfish/v1/Chassis/1/Drives/1" } ] }""");
        Add(Chassis + "/Drives/0", """{ "Id": "0", "Name": "Bay 0", "Model": "Example SSD", "SerialNumber": "EXAMPLE0071", "CapacityBytes": 960197124096, "MediaType": "SSD", "FailurePredicted": false, "Status": { "State": "Enabled", "Health": "OK" } }""");
        Add(Chassis + "/Drives/1", """{ "Id": "1", "Name": "Bay 1", "Model": "Example SSD", "SerialNumber": "EXAMPLE0072", "CapacityBytes": 960197124096, "MediaType": "SSD", "FailurePredicted": true, "Status": { "State": "Enabled", "Health": "OK" } }""");
        Add(Chassis, """{ "Id": "1", "Thermal": { "@odata.id": "/redfish/v1/Chassis/1/Thermal" }, "Power": { "@odata.id": "/redfish/v1/Chassis/1/Power" } }""");
        Add(Chassis + "/Thermal", """
            {
              "Temperatures": [
                { "MemberId": "0", "Name": "CPU Temp", "ReadingCelsius": 48, "PhysicalContext": "CPU", "Status": { "State": "Enabled", "Health": "OK" } },
                { "MemberId": "1", "Name": "System Temp", "ReadingCelsius": 31, "PhysicalContext": "SystemBoard", "Status": { "State": "Enabled", "Health": "OK" } },
                { "MemberId": "2", "Name": "DIMM B1 Temp", "ReadingCelsius": null, "Status": { "State": "Absent" } }
              ],
              "Fans": [
                { "MemberId": "0", "Name": "FAN1", "Reading": 1400, "ReadingUnits": "RPM", "Status": { "State": "Enabled", "Health": "OK" } },
                { "MemberId": "1", "FanName": "FAN2", "Reading": 0, "ReadingUnits": "RPM", "Status": { "State": "Enabled", "Health": "Critical" } },
                { "MemberId": "2", "Name": "FAN3", "Reading": null, "Status": { "State": "Absent", "Health": null } }
              ]
            }
            """);
        Add(Chassis + "/Power", """
            {
              "PowerSupplies": [ { "MemberId": "0", "Name": "PSU1", "Status": { "State": "Enabled", "Health": "OK" } }, { "MemberId": "1", "Name": "PSU2", "Status": { "State": "Absent" } } ],
              "Voltages": [ { "MemberId": "0", "Name": "12V", "ReadingVolts": 12.192, "Status": { "State": "Enabled", "Health": "OK" } }, { "MemberId": "1", "Name": "VBAT", "ReadingVolts": 2.41, "Status": { "State": "Enabled", "Health": "Warning" } } ]
            }
            """);
        Add(Manager, """{ "Id": "1", "ManagerType": "BMC", "FirmwareVersion": "1.02.03", "EthernetInterfaces": { "@odata.id": "/redfish/v1/Managers/1/EthernetInterfaces" } }""");
        List(Manager + "/EthernetInterfaces", "1", "ToHost");
        Add(Manager + "/EthernetInterfaces/1", """{ "Id": "1", "MACAddress": "00:00:5E:00:53:70", "SpeedMbps": 1000, "IPv4Addresses": [ { "Address": "192.0.2.70", "AddressOrigin": "Static" } ], "IPv6Addresses": [ { "Address": "fe80::200:5eff:fe00:5370", "AddressOrigin": "LinkLocal" } ] }""");
        Add(Manager + "/EthernetInterfaces/ToHost", """{ "Id": "ToHost", "MACAddress": "02:00:5E:00:53:7F", "IPv4Addresses": [ { "Address": "169.254.3.254", "AddressOrigin": "Static" } ] }""");
        return pages;
    }
}
