using System.Net;
using System.Net.NetworkInformation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Integrations.Redfish;

namespace Sockless.Nexus.Tests;

/// <summary>A server that is read through its BMC.</summary>
public sealed class RedfishTests(PostgresFixture postgres) : IAsyncLifetime
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly FakeRedfish _bmc = new();
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _bmc.StartAsync();

    public async ValueTask DisposeAsync()
    {
        await _app.DisposeAsync();
        await _bmc.DisposeAsync();
    }

    private Task<Snapshot> CollectAsync(string password = FakeRedfish.Password, string? pin = "") =>
        new RedfishCollector().CollectAsync(new(_bmc.Address, new Dictionary<string, string> { ["user"] = FakeRedfish.User, ["password"] = password }, pin == "" ? _bmc.Fingerprint : pin), Ct);

    private static string Say(PartFact part) => $"{part.Name}: {part.State?.Text ?? "nothing"} {part.Rpm}{part.Temperature}{part.Volts?.ToString(System.Globalization.CultureInfo.InvariantCulture)}".TrimEnd();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task<Guid> AddAsync(string name, SourceKind kind)
    {
        await _app.ReadyAsync();
        var source = new Source { Name = name, Kind = kind, Address = "https://192.0.2.1/", Enabled = true, NextRunAt = Now.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        return source.Id;
    }

    private async Task SaveAsync(Guid source, Snapshot snapshot)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == source, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
    }

    [Fact]
    public async Task Reads_the_server_and_how_healthy_it_is()
    {
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        Assert.Empty(snapshot.Notes);
        var server = Assert.Single(snapshot.Devices);
        Assert.Equal(("system/11111111-2222-3333-4444-00005e005370", null, "Example", "BOARD-X", "EXAMPLE0070", DeviceKind.Server, true), (server.Key, server.Name, server.Manufacturer, server.Model, server.SerialNumber, server.Kind, server.IsWhole));
        // Not the one between the BMC and the server, which has the same address on many boards.
        Assert.Equal(["LAN 1 00:00:5e:00:53:71 Physical True 1000 ", "LAN 2 00:00:5e:00:53:72 Physical   ", "BMC 00:00:5e:00:53:70 Management  1000 192.0.2.70"],
            server.Interfaces.Select(i => $"{i.Name ?? i.SpareName} {MacAddress.Format(i.Mac!)} {i.Kind} {i.IsUp} {i.SpeedMbps} {string.Join(' ', i.Addresses.Select(a => a.Ip))}"));

        var hardware = server.Hardware!;
        Assert.Equal(("Example CPU 8C", 16, 64L << 30, true, "2.1", "1.02.03", 48, 31), (hardware.Processor, hardware.Cores, hardware.MemoryBytes, hardware.IsOn, hardware.Bios, hardware.ManagementFirmware, hardware.ProcessorTemperature, hardware.Temperature));
        Assert.Equal(["FAN1: OK 1400", "FAN2: Critical 0"], hardware.Fans.Select(Say)); // an empty connector is not a broken fan
        Assert.Equal(["PSU1: OK"], hardware.PowerSupplies.Select(Say));
        Assert.Equal(["Processors: OK", "Memory: OK", "CPU Temp: OK 48", "System Temp: OK 31", "12V: OK 12.19", "VBAT: Warning 2.41"], hardware.Sensors.Select(Say));
        Assert.Equal(["Bay 0 EXAMPLE0071 OK", "Bay 1 EXAMPLE0072 Failure predicted"], hardware.Disks.Select(d => $"{d.Name} {d.SerialNumber} {d.State?.Text}"));
        Assert.All(_bmc.Requests, r => Assert.StartsWith("GET /redfish/v1", r));
    }

    [Fact]
    public async Task A_server_that_is_off_is_not_broken()
    {
        _bmc.Pages[FakeRedfish.System]["PowerState"] = "Off";
        var hardware = Assert.Single((await CollectAsync()).Devices).Hardware!;
        Assert.False(hardware.IsOn);
        Assert.Null(hardware.ProcessorTemperature);
        Assert.All(hardware.Fans.Concat(hardware.Sensors), p => Assert.Equal((null, null, null, null), (p.State, p.Rpm, p.Temperature, p.Volts)));
    }

    [Fact]
    public async Task What_a_licence_forbids_is_a_note_and_what_fails_makes_it_partial()
    {
        _bmc.Refused[FakeRedfish.Chassis + "/Thermal"] = 403;
        var snapshot = await CollectAsync();
        Assert.Contains("licence", Assert.Single(snapshot.Notes));
        Assert.True(snapshot.IsComplete);
        Assert.Single(snapshot.Devices[0].Hardware!.PowerSupplies);

        _bmc.Refused[FakeRedfish.Chassis + "/Thermal"] = 500;
        Assert.Contains("Temperatures and fans", Assert.Single((await CollectAsync()).Problems));
        _bmc.Refused[FakeRedfish.System] = 500; // a server that can't be read is no server that is gone
        await Assert.ThrowsAnyAsync<SourceException>(() => CollectAsync());
    }

    [Fact]
    public async Task Says_what_is_wrong_and_sends_nothing_to_a_stranger()
    {
        Assert.Contains("user or password", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync("wrong"))).Message);
        _bmc.Requests.Clear();
        await Assert.ThrowsAsync<UntrustedSourceException>(() => CollectAsync(pin: null));
        await Assert.ThrowsAsync<UntrustedSourceException>(() => CollectAsync(pin: new string('A', 64)));
        Assert.Empty(_bmc.Requests);

        _bmc.Pages.Remove("/redfish/v1");
        Assert.Contains("no Redfish", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
    }

    [Theory]
    [InlineData("//192.0.2.99/redfish/v1/Systems")]
    [InlineData("https://192.0.2.99/redfish/v1/Systems")]
    [InlineData("/other")]
    public async Task Never_follows_a_link_to_elsewhere(string link)
    {
        _bmc.Pages["/redfish/v1"]["Systems"]!["@odata.id"] = link;
        Assert.Contains("like Redfish", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
        Assert.Equal("GET /redfish/v1/", Assert.Single(_bmc.Requests));
    }

    [Fact]
    public async Task Without_an_id_it_goes_by_the_serial_number_and_never_by_the_address()
    {
        _bmc.Pages[FakeRedfish.System]["UUID"] = "00000000-0000-0000-0000-000000000000";
        Assert.Equal("serial/EXAMPLE0070", Assert.Single((await CollectAsync()).Devices).Key);
        _bmc.Pages[FakeRedfish.System]["SerialNumber"] = "0123456789";
        Assert.Contains("which server", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
    }

    [Fact]
    public async Task It_is_the_same_device_as_its_agent_and_a_critical_part_gives_an_alert()
    {
        var (bmc, agent) = (await AddAsync("BMC", SourceKind.Redfish), await AddAsync("server-1", SourceKind.Agent));
        await SaveAsync(bmc, await CollectAsync());
        var host = new Snapshot();
        host.Devices.Add(new("host")
        {
            IsWhole = true, Name = "server-1", Kind = DeviceKind.Server, SystemId = Guid.Parse("11111111-2222-3333-4444-00005e005370"), SerialNumber = "SOMETHING-ELSE",
            Interfaces = [new("eno1") { Mac = PhysicalAddress.Parse("00005E005371"), Kind = InterfaceKind.Physical }],
            Hardware = new("Example CPU 8C", 16, 60L << 30, [new("sda", "Example SSD", "EXAMPLE0071", 960197124096, true), new("sdb", "Other", "EXAMPLE0073", 1000, false)]),
        });
        await SaveAsync(agent, host);

        var device = await QueryAsync(db => db.Devices.Include(d => d.Interfaces).SingleAsync(Ct));
        Assert.Equal("server-1", device.Name);
        Assert.Equal(["BMC", "LAN 2", "eno1"], device.Interfaces.Select(i => i.Name).Order(StringComparer.Ordinal)); // the name of its system is better

        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = WebUtility.HtmlDecode(await viewer.GetStringAsync($"/devices/{device.Id}", Ct));
        Assert.Contains("6 sensors, 1 with a problem", html);
        Assert.Contains("2.41 V", html);
        Assert.Contains("1.02.03", html);
        Assert.Contains("Failure predicted", html);
        Assert.Contains("EXAMPLE0073", html); // only the agent knows this disk
        Assert.Equal(2, html.Split("EXAMPLE0071").Length); // and this one is there once

        Task<List<string>> TitlesAsync() => QueryAsync(db => db.Alerts.Where(a => a.Kind == AlertKind.Storage && a.OpenedAt != null).OrderBy(a => a.Title).Select(a => a.Title).ToListAsync(Ct));
        var watch = _app.Services.GetRequiredService<WatchForProblems>();
        await watch.CheckAsync(Now, Ct);
        Assert.Equal(["Bay 1 of server-1 needs attention", "FAN2 of server-1 has failed or is failing"], await TitlesAsync()); // a warning of a sensor has to last
        await watch.CheckAsync(Now + FindProblems.SensorPatience + TimeSpan.FromMinutes(1), Ct);
        Assert.Contains("VBAT of server-1 is outside its normal range", await TitlesAsync());

        _bmc.Pages[FakeRedfish.Chassis + "/Thermal"]["Temperatures"]![0]!["Status"]!["Health"] = "Critical";
        await SaveAsync(bmc, await CollectAsync());
        await watch.CheckAsync(Now.AddMinutes(30), Ct);
        Assert.Contains("CPU Temp of server-1 is critical", await TitlesAsync());
    }
}
