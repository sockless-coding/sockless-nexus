using System.Globalization;

namespace Sockless.Nexus.Fakes;

/// <summary>Answers like the local API of UniFi Network. Written from its published schema (10.1.68), not recorded from a real one.</summary>
public sealed class FakeUniFi : FakeHttps
{
    public const string Key = "made-up-key-0000000000000000000001";
    private const string Site = "11111111-0000-4000-8000-000000000000", Switch = "11111111-0000-4000-8000-000000000001", AccessPoint = "11111111-0000-4000-8000-000000000002", Iot = "11111111-0000-4000-8000-000000000003", Main = "11111111-0000-4000-8000-000000000004";

    /// <summary>MAC, name, address, and whether it is wireless.</summary>
    public List<(string Mac, string Name, string Ip, bool Wireless)> Clients { get; } = [("00:00:5e:00:53:21", "tv", "192.0.2.41", true), ("00:00:5e:00:53:22", "00:00:5e:00:53:22", "192.0.2.42", false)];

    /// <summary>More than anyone asked for is never given, as with the real one.</summary>
    public int PageLimit { get; set; } = 200;
    public string SwitchIp { get; set; } = "192.0.2.3";
    public string? FailsAt { get; set; }
    public string Version { get; set; } = "10.1.68";

    /// <summary>Networks that were added, with their VLAN.</summary>
    public Dictionary<string, (int Vlan, string Name)> Added { get; } = [];
    public bool InUse { get; set; }

    /// <summary>What was done, as "RESTART /path".</summary>
    public System.Collections.Concurrent.ConcurrentQueue<string> Done { get; } = [];

    protected override async Task AnswerAsync(HttpContext context)
    {
        if (context.Request.Headers["X-API-KEY"] != Key)
        {
            context.Response.StatusCode = 401;
            return;
        }
        var path = context.Request.Path.Value!;
        if (FailsAt is not null && path.Contains(FailsAt, StringComparison.Ordinal))
        {
            context.Response.StatusCode = 503;
            return;
        }
        path = path.Replace("/proxy/network/integration/v1", "", StringComparison.Ordinal);
        if (context.Request.Method != "GET")
        {
            context.Response.StatusCode = await ChangeAsync(context.Request, path);
            return;
        }
        object? answer = path switch
        {
            "/info" => new { applicationVersion = Version },
            _ when path.EndsWith("/references", StringComparison.Ordinal) => new { referenceResources = InUse ? (object[])[new { resourceType = "WIFI", referenceCount = 1 }] : [] },
            "/sites" => Page(context, [new { id = Site, internalReference = "default", name = "Default" }]),
            $"/sites/{Site}/devices" => Page(context,
            [
                new { id = Switch, macAddress = "00:00:5e:00:53:11", ipAddress = SwitchIp, name = "sw-attic", model = "USW Example 8", state = "ONLINE", supported = true, firmwareVersion = "7.0.1", firmwareUpdatable = false, features = (string[])["switching"], interfaces = (string[])["ports"] },
                new { id = AccessPoint, macAddress = "00:00:5e:00:53:12", ipAddress = "192.0.2.4", name = "ap-hall", model = "U6 Example", state = "ONLINE", supported = true, firmwareVersion = "6.6.55", firmwareUpdatable = true, features = (string[])["accessPoint"], interfaces = (string[])["ports", "radios"] },
            ]),
            $"/sites/{Site}/devices/{Switch}" => new
            {
                id = Switch, macAddress = "00:00:5e:00:53:11", name = "sw-attic", features = new { switching = new { } },
                interfaces = new
                {
                    ports = (object[])
                    [
                        new { idx = 1, state = "UP", connector = "RJ45", maxSpeedMbps = 1000, speedMbps = 1000, poe = new { standard = "802.3at", type = 2, enabled = true, state = "UP" } },
                        new { idx = 2, state = "DOWN", connector = "RJ45", maxSpeedMbps = 1000, poe = new { standard = "802.3at", type = 2, enabled = false, state = "DOWN" } },
                        new { idx = 10, state = "UP", connector = "SFPPLUS", maxSpeedMbps = 10000, speedMbps = 10000 },
                    ],
                },
            },
            $"/sites/{Site}/devices/{AccessPoint}" => new
            {
                id = AccessPoint, macAddress = "00:00:5e:00:53:12", name = "ap-hall", uplink = new { deviceId = Switch }, features = new { accessPoint = new { } },
                interfaces = new { ports = (object[])[new { idx = 1, state = "UP", connector = "RJ45", maxSpeedMbps = 1000, speedMbps = 1000 }], radios = (object[])[new { wlanStandard = "802.11ax", frequencyGHz = 2.4, channelWidthMHz = 20, channel = 6 }, new { wlanStandard = "802.11ax", frequencyGHz = 5, channelWidthMHz = 80, channel = 36 }] },
            },
            $"/sites/{Site}/networks" => Page(context, [new { management = "GATEWAY", id = Main, name = "Main", enabled = true, vlanId = 1 }, new { management = "UNMANAGED", id = Iot, name = "IoT", enabled = true, vlanId = 20 }, .. Added.Select(a => (object)new { management = "UNMANAGED", id = a.Key, name = a.Value.Name, enabled = true, vlanId = a.Value.Vlan })]),
            $"/sites/{Site}/networks/{Main}" => new { management = "GATEWAY", id = Main, name = "Main", enabled = true, vlanId = 1, ipv4Configuration = new { hostIpAddress = "192.0.2.1", prefixLength = 24 } },
            $"/sites/{Site}/clients" => Page(context, [.. Clients.Select((c, at) => (object)new { type = c.Wireless ? "WIRELESS" : "WIRED", id = $"22222222-0000-4000-8000-{at:000000000000}", name = c.Name, ipAddress = c.Ip, macAddress = c.Mac, uplinkDeviceId = c.Wireless ? AccessPoint : Switch, access = new { type = "DEFAULT" } }),
                new { type = "VPN", id = "33333333-0000-4000-8000-000000000000", name = "away", ipAddress = "198.51.100.9", access = new { type = "DEFAULT" } }]),
            _ => null,
        };
        if (answer is null)
            context.Response.StatusCode = 404;
        else
            await context.Response.WriteAsJsonAsync(answer);
    }

    private async Task<int> ChangeAsync(HttpRequest request, string path)
    {
        const string networks = $"/sites/{Site}/networks";
        if (request.Method == "DELETE")
            return Added.Remove(path.Split('/')[^1]) ? 200 : 404;
        var body = (await System.Text.Json.JsonDocument.ParseAsync(request.Body)).RootElement;
        if (path == networks && body.GetProperty("management").GetString() == "UNMANAGED" && body.GetProperty("enabled").GetBoolean())
        {
            Added[Guid.NewGuid().ToString()] = (body.GetProperty("vlanId").GetInt32(), body.GetProperty("name").GetString()!);
            return 201;
        }
        if (path is $"/sites/{Site}/devices/{AccessPoint}/actions" or $"/sites/{Site}/devices/{Switch}/interfaces/ports/1/actions")
        {
            Done.Enqueue($"{body.GetProperty("action").GetString()} {path.Split('/')[^2]}");
            return 200;
        }
        return 400;
    }

    private object Page(HttpContext context, object[] all)
    {
        int Query(string name, int normal) => int.TryParse(context.Request.Query[name], CultureInfo.InvariantCulture, out var value) ? value : normal;
        var (offset, limit) = (Query("offset", 0), Math.Min(Query("limit", 25), PageLimit));
        var data = all.Skip(offset).Take(limit).ToArray();
        return new { offset, limit, count = data.Length, totalCount = all.Length, data };
    }
}
