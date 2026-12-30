using System.Text;
using System.Text.Json;

namespace Sockless.Nexus.Fakes;

/// <summary>Answers like an SLZB coordinator with two radios, one for Zigbee and one for Thread. The names follow pysmlight 0.6.3.</summary>
public sealed class FakeSlzb : FakeHttps
{
    public const string User = "nexus", Password = "made-up-password";

    protected override bool HasCertificate => false;

    /// <summary>The names as they are here, because the real one doesn't start all of them with a small letter.</summary>
    private static readonly JsonSerializerOptions AsWritten = new();

    public bool HasSensors { get; set; } = true;
    public bool IsOld { get; set; }

    protected override async Task AnswerAsync(HttpContext context)
    {
        if (context.Request.Headers.Authorization != "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{User}:{Password}")))
            context.Response.StatusCode = 401;
        else if (context.Request.Path == "/ha_info" && !IsOld)
            await context.Response.WriteAsJsonAsync(new
            {
                Info = new
                {
                    MAC = "00:00:5E:00:53:60", model = "SLZB-EXAMPLE", hostname = "zigbee-hub", device_ip = "192.0.2.60", sw_version = "v3.2.6", coord_mode = 0, zb_hw = "CHIP-A", zb_type = 0, zb_version = 20250101,
                    radios = new object[] { new { chip_index = 0, zb_hw = "CHIP-A", zb_version = 20250101, zb_type = 0, zb_channel = 0 }, new { chip_index = 1, zb_hw = "CHIP-B", zb_version = 20250202, zb_type = 2, zb_channel = 0 } },
                },
            }, AsWritten);
        else if (context.Request.Path == "/ha_sensors" && HasSensors)
            await context.Response.WriteAsJsonAsync(new { Sensors = new { esp32_temp = "39.44", zb_temp = "35.76", zb_temp2 = "34.20", uptime = 86400, socket_uptime = 3600, socket2_uptime = 0, ethernet = true, wifi_connected = false } }, AsWritten);
        else
            context.Response.StatusCode = 404;
    }
}
