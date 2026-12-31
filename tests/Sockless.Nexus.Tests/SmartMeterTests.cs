using System.Net;
using System.Net.Sockets;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.SmartMeter;

namespace Sockless.Nexus.Tests;

/// <summary>A smart meter behind a gateway on its P1 port, and the page about phases.</summary>
public sealed class SmartMeterTests(PostgresFixture postgres) : IAsyncDisposable
{
    /// <summary>A published example: TELEGRAM_V5 of dsmr_parser. Its checksum was made by somebody else, so it proves ours.</summary>
    private static readonly string Example = string.Join("\r\n",
        @"/ISk5\2MT382-1000", "", "1-3:0.2.8(50)", "0-0:1.0.0(170102192002W)", "0-0:96.1.1(4B384547303034303436333935353037)", "1-0:1.8.1(000004.426*kWh)", "1-0:1.8.2(000002.399*kWh)", "1-0:2.8.1(000002.444*kWh)",
        "1-0:2.8.2(000000.000*kWh)", "0-0:96.14.0(0002)", "1-0:1.7.0(00.244*kW)", "1-0:2.7.0(00.000*kW)", "0-0:96.7.21(00013)", "0-0:96.7.9(00000)", "1-0:99.97.0(0)(0-0:96.7.19)", "1-0:32.32.0(00000)", "1-0:52.32.0(00000)",
        "1-0:72.32.0(00000)", "1-0:32.36.0(00000)", "1-0:52.36.0(00000)", "1-0:72.36.0(00000)", "0-0:96.13.0()", "1-0:32.7.0(0230.0*V)", "1-0:52.7.0(0230.0*V)", "1-0:72.7.0(0229.0*V)", "1-0:31.7.0(0.48*A)", "1-0:51.7.0(0.44*A)",
        "1-0:71.7.0(0.86*A)", "1-0:21.7.0(00.070*kW)", "1-0:41.7.0(00.032*kW)", "1-0:61.7.0(00.142*kW)", "1-0:22.7.0(00.000*kW)", "1-0:42.7.0(00.000*kW)", "1-0:62.7.0(00.000*kW)", "0-1:24.1.0(003)",
        "0-1:96.1.0(3232323241424344313233343536373839)", "0-1:24.2.1(170102161005W)(00000.107*m3)", "0-2:24.1.0(003)", "0-2:96.1.0()", "!6EEE", "");

    private readonly NexusApp _app = new(postgres.NewDatabase());
    private readonly FakeSmartMeter _meter = new() { Every = TimeSpan.FromMilliseconds(50) };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask DisposeAsync()
    {
        await _meter.DisposeAsync();
        await _app.DisposeAsync();
    }

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private static Task<Snapshot> ReadAsync(string address, double seconds = 10) =>
        new SmartMeterCollector { Patience = TimeSpan.FromSeconds(seconds) }.CollectAsync(new(address, new Dictionary<string, string>(), null), Ct);

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")] // as some gateways pass it on
    public void A_published_example_is_understood(string end)
    {
        var received = new StringBuilder("61.7.0(00.142*kW)\r\n!1234\r\n" + Example.Replace("\r\n", end) + "/ISk5");
        var telegram = Telegram.Take(received, out var isDamaged)!;
        Assert.False(isDamaged);
        Assert.Equal("/ISk5", received.ToString()); // the next one is on its way
        Assert.Equal(("MT382-1000", "K8EG004046395507"), (telegram.Header, telegram.SerialNumber));
        var meter = telegram.Read()!;
        Assert.Equal(244, meter.Watts);
        Assert.Equal([new(Phases.L1, 70, 0.48m, 230m), new(Phases.L2, 32, 0.44m, 230m), new(Phases.L3, 142, 0.86m, 229m)], meter.Phases);
    }

    [Fact]
    public void Damage_is_noticed_and_older_meters_have_no_checksum()
    {
        Assert.Null(Telegram.Take(new(Example.Replace("00.244", "90.244")), out var isDamaged));
        Assert.True(isDamaged);
        Assert.Null(Telegram.Take(new(Example[..^4]), out isDamaged)); // not all of it is there yet
        Assert.False(isDamaged);

        var old = Telegram.Take(new("/KMP5 KA6U001585575011\r\n\r\n0-0:96.1.1(ZZ-1)\r\n1-0:1.7.0(0000.98*kW)\r\n1-0:2.7.0(0001.10*kW)\r\n!\r\n"), out _)!;
        Assert.Equal(("KA6U001585575011", "ZZ-1"), (old.Header, old.SerialNumber));
        Assert.Equal(-120, old.Read()!.Watts); // gives back
        Assert.Empty(old.Read()!.Phases);

        // A unit that nobody expects is no number, and a meter that says nothing about power is no reading.
        Assert.Null(Telegram.Take(new("/ABC5 X\r\n\r\n1-0:1.7.0(12.5*MW)\r\n1-0:31.7.0(1*A)\r\n!\r\n"), out _)!.Read());
        Assert.Null(Telegram.Take(new("/ABC5 X\r\n\r\n0-0:96.1.1(0A0D07)\r\n!\r\n"), out _)!.SerialNumber);
    }

    [Theory]
    [InlineData("192.0.2.7", "tcp://192.0.2.7:23/")]
    [InlineData(" meter.example.com:2001 ", "tcp://meter.example.com:2001/")]
    [InlineData("tcp://[2001:db8::7]", "tcp://[2001:db8::7]:23/")]
    [InlineData("http://192.0.2.7", null)]
    [InlineData("tcp://me:secret@192.0.2.7", null)]
    [InlineData("192.0.2.7/api", null)]
    [InlineData("", null)]
    public void Addresses(string text, string? expected) => Assert.Equal(expected, new SmartMeterCollector().ParseAddress(text));

    [Fact]
    public async Task The_first_whole_message_counts_and_nothing_is_sent()
    {
        _meter.Damaged = 2; // after the one that is cut off
        _meter.Start();
        var fact = Assert.Single((await ReadAsync(_meter.Address)).Devices);
        Assert.Equal(("meter/EXAMPLE0001", "EXAMPLE-3P", 3450), (fact.Key, fact.Model, fact.Meter!.Watts));
        Assert.Equal(-400, fact.Meter.Phases[2].Watts);
        Assert.Equal((0, 0), (_meter.Damaged, _meter.Received));
    }

    [Fact]
    public async Task What_goes_wrong_is_said()
    {
        _meter.Start();
        async Task<string> FailsAsync(string address) => (await Assert.ThrowsAsync<SourceException>(() => ReadAsync(address, 0.7))).Message;
        _meter.Damaged = int.MaxValue;
        Assert.Contains("damaged", await FailsAsync(_meter.Address));
        (_meter.Damaged, _meter.Message) = (0, null);
        Assert.Contains("sends nothing", await FailsAsync(_meter.Address));
        _meter.Message = "login: ";
        Assert.Contains("not a message of a smart meter", await FailsAsync(_meter.Address));
        _meter.Message = "/ABC5 X\r\n\r\n0-0:96.1.1(41424344)\r\n!";
        Assert.Contains("don't say how much power", await FailsAsync(_meter.Address));
        _meter.Message = "/ABC5 X\r\n\r\n1-0:1.7.0(00.500*kW)\r\n!";
        var snapshot = await ReadAsync(_meter.Address);
        Assert.True(snapshot.IsComplete);
        Assert.Contains("not for each phase", Assert.Single(snapshot.Notes));
        Assert.Equal("meter/X", snapshot.Devices[0].Key); // no number, so how it names itself

        var closed = new TcpListener(IPAddress.Loopback, 0);
        closed.Start();
        var port = ((IPEndPoint)closed.LocalEndpoint).Port;
        closed.Stop();
        Assert.Contains("can't be reached", await FailsAsync($"tcp://127.0.0.1:{port}/"));
    }

    [Fact]
    public async Task Phases_show_their_power_and_what_is_on_them()
    {
        await _app.ReadyAsync();
        var viewer = await _app.SignedInAsync(Role.Viewer);
        async Task<string> GetAsync(string url) => WebUtility.HtmlDecode(await viewer.GetStringAsync(url, Ct));
        Assert.Contains("Nothing is known about phases yet", await GetAsync("/phases"));

        // Entered as an Admin would, in a kind of source that asks for nothing but an address.
        _meter.Start();
        var admin = await _app.SignedInAsync(Role.Admin);
        var created = await admin.SubmitAsync("/sources/new/SmartMeter", new() { ["Input.Name"] = "Meter", ["Input.Address"] = _meter.Address, ["Input.IntervalMinutes"] = "5" });
        Assert.Equal(HttpStatusCode.Redirect, created.StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await admin.GetAsync(created.Headers.Location, Ct)).StatusCode);

        Device Make(string name, DeviceKind kind, Phases phases)
        {
            var device = new Device { Phases = phases };
            (device.Entered.Name, device.Entered.Kind) = (name, kind);
            return device;
        }
        var (outlet, lamp, charger) = (Make("Counter", DeviceKind.PowerOutlet, Phases.L2), Make("lamp <1>", DeviceKind.Light, Phases.None), Make("charger", DeviceKind.Other, Phases.L1 | Phases.L2 | Phases.L3));
        var others = Enumerable.Range(1, 11).Select(i => Make($"thing {i}", DeviceKind.Other, Phases.L3)).ToList();
        await QueryAsync(async db =>
        {
            db.Devices.AddRange([outlet, lamp, charger, .. others]);
            db.Cables.Add(new() { Kind = CableKind.Power, FromId = lamp.Id, ToId = outlet.Id });
            (await db.Sources.SingleAsync(Ct)).Enabled = true;
            return await db.SaveChangesAsync(Ct);
        });
        Assert.DoesNotContain("<th>Power</th>", await GetAsync("/phases")); // no meter was read yet

        await using (var scope = _app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(Ct);
            await db.LockAsync(NexusLock.Inventory, Ct);
            var source = await db.Sources.SingleAsync(Ct);
            await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), source, await ReadAsync(_meter.Address), null, DateTimeOffset.UtcNow, Ct);
            await transaction.CommitAsync(Ct);

            // It is no gap in the protected paths: Nexus doesn't reach the meter itself over the network.
            var topology = scope.ServiceProvider.GetRequiredService<TopologyReader>();
            var meter = await db.Devices.AsNoTracking().SingleAsync(d => d.Discovered.Kind == DeviceKind.EnergyMeter, Ct);
            var paths = await topology.ProtectAsync(await topology.ReadAsync(Ct), Ct);
            Assert.DoesNotContain(meter.Id, paths.Devices.Keys);
            var page = await GetAsync($"/devices/{meter.Id}");
            Assert.Contains("2210 W, 9.52 A, 231.4 V", page);
            Assert.Contains("gives back 400 W", page);
            Assert.DoesNotContain("Connected to", page);
        }

        var html = await GetAsync("/phases");
        Assert.Contains("3450 W in all", html);
        var rows = html.Split("<tr>")[2..];
        Assert.Contains("2210 W", rows[0]);
        Assert.Contains("charger", rows[0]);
        Assert.DoesNotContain("lamp", rows[0]);
        Assert.Contains("lamp <1>", rows[1]); // through its outlet, which is only counted
        Assert.DoesNotContain(">Counter<", rows[1]);
        Assert.Contains("with 1 outlet", rows[1]);
        Assert.Contains("and 2 more", rows[2]);
        Assert.DoesNotContain("Can't be read", html);
        await QueryAsync(async db => { (await db.Sources.SingleAsync(Ct)).Failures = 2; return await db.SaveChangesAsync(Ct); });
        Assert.Contains("Can't be read", await GetAsync("/phases"));
    }
}
