using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Agent;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Tests;

/// <summary>What the agent reads about a UPS, and what Nexus makes of it. All answers are made up.</summary>
public sealed class UpsTests(PostgresFixture postgres) : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly Uri Nowhere = new("http://127.0.0.1:9/");
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    /// <summary>Answers like upsd, in the form of its docs/net-protocol.txt.</summary>
    private sealed class FakeNut : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public string Status { get; set; } = "OL CHRG";
        public string? Error { get; set; }
        public string? CopyOf { get; set; }
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public FakeNut()
        {
            _listener.Start();
            _ = ServeAsync();
        }

        private async Task ServeAsync()
        {
            try
            {
                while (true)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    using var reader = new StreamReader(client.GetStream());
                    while (await reader.ReadLineAsync() is { } line && line != "LOGOUT")
                        await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(line switch
                        {
                            "LIST UPS" when CopyOf is not null => "BEGIN LIST UPS\nUPS rack \"Big\"\nUPS nas \"Big\"\nEND LIST UPS\n",
                            "LIST VAR nas" when Error is not null => $"ERR {Error}\n",
                            "LIST VAR nas" => $"BEGIN LIST VAR nas\nVAR nas device.type \"ups\"\nVAR nas driver.name \"dummy-ups\"\nVAR nas driver.parameter.port \"{CopyOf}\"\nVAR nas ups.status \"{Status}\"\nEND LIST VAR nas\n",
                            "LIST UPS" => "BEGIN LIST UPS\nUPS rack \"The \\\"big\\\" one\"\nUPS strip \"Unavailable\"\nEND LIST UPS\n",
                            "LIST VAR strip" => "BEGIN LIST VAR strip\nVAR strip device.type \"pdu\"\nEND LIST VAR strip\n",
                            "LIST VAR rack" when Error is not null => $"ERR {Error}\n",
                            "LIST VAR rack" => $"BEGIN LIST VAR rack\nVAR rack device.type \"ups\"\nVAR rack ups.mfr \"Example\"\nVAR rack ups.model \"UPS 3000\"\nVAR rack ups.serial \"UPS-0001\"\nVAR rack battery.charge \"97.6\"\nVAR rack battery.runtime \"1625\"\nVAR rack ups.load \"23\"\nVAR rack input.voltage \"231.4\"\nVAR rack ups.status \"{Status}\"\nEND LIST VAR rack\n",
                            _ => "ERR UNKNOWN-COMMAND\n",
                        }));
                }
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or IOException)
            {
                // stopped
            }
        }

        public void Dispose() => _listener.Dispose();
    }

    [Fact]
    public async Task Nut_is_read_without_a_password()
    {
        using var nut = new FakeNut();
        var reader = new UpsReader(() => new(nut.Port, true, Nowhere, false));
        var (found, problems) = await reader.ReadAsync(Ct);
        Assert.Empty(problems);
        Assert.Equal(new UpsReport("nut:rack")
        {
            Name = "The \"big\" one", Manufacturer = "Example", Model = "UPS 3000", SerialNumber = "UPS-0001", Power = UpsPower.Mains, IsCharging = true, ChargePercent = 98, RuntimeSeconds = 1625, LoadPercent = 23, InputVolts = 231.4m,
        }, Assert.Single(found)); // and not the power strip

        nut.Status = "ALARM OB DISCHRG LB RB OVER";
        var ups = (await reader.ReadAsync(Ct)).Found.Single();
        Assert.Equal((UpsPower.Battery, false, true, true, true), (ups.Power, ups.IsCharging, ups.IsBatteryLow, ups.NeedsBattery, ups.IsOverloaded));

        nut.Error = "DATA-STALE"; // it lost the cable, which leaves the UPS where it is
        (found, problems) = await reader.ReadAsync(Ct);
        Assert.Equal((true, 0), (found.Single().IsLost, problems.Count));
        nut.Error = "ACCESS-DENIED";
        (found, problems) = await reader.ReadAsync(Ct);
        Assert.Equal((0, 1), (found.Count, problems.Count));
    }

    [Theory]
    [InlineData("rack@localhost", true)]
    [InlineData("rack@127.0.0.1:3493", true)]
    [InlineData("rack@[::1]:3493", true)]
    [InlineData("rack@192.0.2.10", false)] // another machine has one with the same name
    [InlineData("other@localhost", false)]
    [InlineData("example.dev", false)]
    public async Task A_second_name_for_the_same_ups_is_not_another_one(string port, bool isCopy)
    {
        using var nut = new FakeNut { CopyOf = port };
        var reader = new UpsReader(() => new(nut.Port, true, Nowhere, false));
        string[] expected = isCopy ? ["nut:rack"] : ["nut:rack", "nut:nas"];
        Assert.Equal(expected, (await reader.ReadAsync(Ct)).Found.Select(u => u.Id));
        nut.Error = "DATA-STALE"; // then it no longer says that it is a copy
        var (found, problems) = await reader.ReadAsync(Ct);
        Assert.Equal(expected, found.Select(u => u.Id));
        Assert.Empty(problems);
    }

    [Fact]
    public async Task Software_that_should_answer_and_does_not_is_a_problem()
    {
        using var nut = new FakeNut();
        var port = nut.Port;
        nut.Dispose();
        Assert.Contains("upsd", (await new UpsReader(() => new(port, true, Nowhere, false)).ReadAsync(Ct)).Problems.Single());
        Assert.Empty((await new UpsReader(() => new(port, false, Nowhere, false)).ReadAsync(Ct)).Problems); // most machines have none
        Assert.Contains("Eaton", (await new UpsReader(() => new(port, false, new($"http://127.0.0.1:{port}/"), true)).ReadAsync(Ct)).Problems.Single());
    }

    [Fact]
    public async Task A_power_cut_does_not_wait_for_the_next_report()
    {
        using var nut = new FakeNut();
        var reader = new UpsReader(() => new(nut.Port, true, Nowhere, false));
        var known = (await reader.ReadAsync(Ct)).Found;
        var look = TimeSpan.FromMilliseconds(50);
        Assert.False(await reader.WaitAsync(TimeSpan.FromMilliseconds(300), known, Ct, look)); // nothing happened

        var waiting = reader.WaitAsync(TimeSpan.FromMinutes(5), known, Ct, look);
        var clock = Stopwatch.StartNew();
        nut.Status = "OB DISCHRG";
        Assert.True(await waiting);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30));
    }

    [Fact]
    public void Eaton_ups_companion_is_understood()
    {
        static UpsReport Read(string status) => UpsReader.FromEaton(Encoding.UTF8.GetBytes($$$"""{"deviceInfo":{"name":"Example 1200"},"status":{{{{status}}}}}"""));
        const string Fine = "\"comLost\":0,\"serialNumber\":null,\"firmwareVersion\":2,\"nominalPower\":1200,\"outputPower\":192,\"outputLoadLevel\":20,\"acPresent\":1,\"charging\":1,\"batteryCapacity\":100,\"batteryRunTime\":1612,\"outputStatus\":1";
        Assert.Equal(new UpsReport("eaton") { Manufacturer = "Eaton", Model = "Example 1200", Firmware = "2", Power = UpsPower.Mains, IsCharging = true, ChargePercent = 100, RuntimeSeconds = 1612, LoadPercent = 20, Watts = 192, RatedVoltAmperes = 1200 }, Read(Fine));
        var cut = Read("\"acPresent\":0,\"discharging\":1,\"batteryRunTime\":-1,\"batteryLow\":1,\"outputStatus\":1");
        Assert.Equal((UpsPower.Battery, false, null, true), (cut.Power, cut.IsCharging, cut.RuntimeSeconds, cut.IsBatteryLow));
        Assert.True(Read(Fine.Replace("\"comLost\":0", "\"comLost\":1")).IsLost);
        Assert.Throws<IOException>(() => UpsReader.FromEaton("[]"u8.ToArray()));
    }

    // ---- Nexus ----

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<string> EnrolledAsync()
    {
        await _app.ReadyAsync();
        var (credential, source) = (AgentSecret.Create(), new Source { Name = "server-1", Kind = SourceKind.Agent, Enabled = true });
        await QueryAsync(db =>
        {
            db.Sources.Add(source);
            db.Agents.Add(new() { SourceId = source.Id, CredentialHash = AgentSecret.Hash(credential), LastContactAt = Now });
            return db.SaveChangesAsync(Ct);
        });
        return credential;
    }

    private async Task ReportAsync(string credential, params UpsReport[] ups)
    {
        await QueryAsync(db => db.Agents.ExecuteUpdateAsync(a => a.SetProperty(x => x.LastReportAt, (DateTimeOffset?)null), Ct));
        using var request = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.ReportPath) { Content = JsonContent.Create(new AgentReport { Host = new() { Name = "server-1", SerialNumber = "SN-1" }, Ups = [.. ups] }, ProtocolJson.Default.AgentReport) };
        request.Headers.Authorization = new("Bearer", credential);
        Assert.Equal(HttpStatusCode.OK, (await _app.Browser().SendAsync(request, Ct)).StatusCode);
    }

    private static UpsReport Ups(UpsPower power = UpsPower.Mains) => new("nut:rack") { Manufacturer = "Example", Model = "UPS 3000", SerialNumber = "UPS-0001", Power = power, ChargePercent = 80, RuntimeSeconds = 1625, LoadPercent = 23 };

    private Task<List<Device>> UpsesAsync() => QueryAsync(async db => (await db.Devices.AsNoTracking().ToListAsync(Ct)).Where(d => d.Kind == DeviceKind.Ups).ToList());

    [Fact]
    public async Task A_ups_is_a_device_of_its_own_and_stays_one_when_its_cable_is_out()
    {
        var credential = await EnrolledAsync();
        await ReportAsync(credential, Ups());
        var ups = Assert.Single(await UpsesAsync());
        Assert.Equal(("UPS 3000", "Example", "UPS-0001", null), (ups.Name, ups.Manufacturer, ups.SerialNumber, ups.HostId));
        Assert.Equal(2, await QueryAsync(db => db.Devices.CountAsync(Ct)));

        await ReportAsync(credential, new UpsReport("nut:rack") { IsLost = true });
        ups = Assert.Single(await UpsesAsync());
        Assert.Equal(("UPS 3000", "UPS-0001", DeviceStatus.Active), (ups.Name, ups.SerialNumber, ups.Status));
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var page = WebUtility.HtmlDecode(await viewer.GetStringAsync($"/devices/{ups.Id}", Ct));
        Assert.Contains("can't read it at the moment", page);
        Assert.Contains("27 minutes", page);
        Assert.Contains("On mains", page);
        var reader = (await QueryAsync(db => db.Devices.AsNoTracking().ToListAsync(Ct))).Single(d => d.Kind != DeviceKind.Ups).Id;
        foreach (var html in new[] { page, WebUtility.HtmlDecode(await viewer.GetStringAsync("/ups", Ct)) })
        {
            Assert.Contains($"<a href=\"/devices/{reader}\">server-1</a>", html);
            Assert.DoesNotContain("/shutdown", html); // not for a Viewer
        }
        Assert.Contains("80%", await viewer.GetStringAsync("/ups", Ct));

        await ReportAsync(credential, Ups() with { SerialNumber = null }); // some leave it out now and then
        Assert.Equal("UPS-0001", Assert.Single(await UpsesAsync()).SerialNumber);
        await ReportAsync(credential, Ups() with { SerialNumber = "UPS-0002" }); // another one took its place
        Assert.Equal([DeviceStatus.Missing, DeviceStatus.Active], (await UpsesAsync()).OrderBy(d => d.SerialNumber).Select(d => d.Status));
        await ReportAsync(credential);
        Assert.All(await UpsesAsync(), d => Assert.Equal(DeviceStatus.Missing, d.Status));
    }

    [Fact]
    public async Task A_name_that_was_never_read_or_is_gone_does_not_become_a_device_while_it_is_lost()
    {
        var credential = await EnrolledAsync();
        var (copy, lost) = (Ups() with { Id = "nut:nas", SerialNumber = "000000000000" }, new UpsReport("nut:nas") { IsLost = true });
        await ReportAsync(credential, Ups(), lost); // the machine has only just started
        Assert.Single(await UpsesAsync());

        await ReportAsync(credential, Ups(), copy); // an older agent
        Assert.Equal(2, (await UpsesAsync()).Count);
        await ReportAsync(credential, Ups());
        await ReportAsync(credential, Ups(), lost);
        Assert.Equal([DeviceStatus.Active, DeviceStatus.Missing], (await UpsesAsync()).Select(d => d.Status).Order());
    }

    [Fact]
    public async Task Running_on_the_battery_gives_an_alert_and_another_when_that_is_nearly_empty()
    {
        var credential = await EnrolledAsync();
        async Task<List<string>> CheckAsync(DateTimeOffset at)
        {
            await _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(at, Ct);
            return await QueryAsync(db => db.Alerts.Where(a => a.Kind == AlertKind.Ups && a.OpenedAt != null).OrderBy(a => a.Title).Select(a => a.Title).ToListAsync(Ct));
        }
        await ReportAsync(credential, Ups());
        Assert.Empty(await CheckAsync(Now));
        await ReportAsync(credential, Ups(UpsPower.Battery) with { IsTesting = true });
        Assert.Empty(await CheckAsync(Now));

        await ReportAsync(credential, Ups(UpsPower.Battery));
        Assert.Equal(["UPS 3000 runs on its battery"], await CheckAsync(Now));
        Assert.Contains("80%. By its own estimate it lasts 27 minutes", await QueryAsync(db => db.Alerts.Where(a => a.Kind == AlertKind.Ups).Select(a => a.Message).SingleAsync(Ct)));
        await ReportAsync(credential, Ups(UpsPower.Battery) with { IsBatteryLow = true });
        Assert.Equal(["The battery of UPS 3000 is nearly empty"], await CheckAsync(Now.AddMinutes(1)));

        await ReportAsync(credential, new UpsReport("nut:rack") { IsLost = true }); // that doesn't bring the power back
        Assert.Equal(["The battery of UPS 3000 is nearly empty"], await CheckAsync(Now.AddMinutes(2)));
        Assert.Equal(["The battery of UPS 3000 is nearly empty", "UPS 3000 can't be read"], await CheckAsync(Now.AddMinutes(13)));

        await ReportAsync(credential, Ups());
        Assert.Empty(await CheckAsync(Now.AddMinutes(40)));
        Assert.Equal(2, await QueryAsync(db => db.Events.CountAsync(e => e.Kind == EventKind.Solved, Ct)));
    }
}
