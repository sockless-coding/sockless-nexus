using System.Net;
using System.Net.NetworkInformation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.IntelAmt;

namespace Sockless.Nexus.Tests;

/// <summary>A computer with Intel AMT: reading it, with and without HTTPS, and its power.</summary>
public sealed class IntelAmtTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Key = "system/" + FakeAmt.Id;
    private readonly FakeAmt _amt = new(), _plain = new() { IsEncrypted = false };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        await _amt.StartAsync();
        await _plain.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _amt.DisposeAsync();
        await _plain.DisposeAsync();
    }

    private static Dictionary<string, string> Fields(bool allowed = false, string password = FakeAmt.Password)
    {
        var fields = new Dictionary<string, string> { ["user"] = FakeAmt.User, ["password"] = password };
        if (allowed)
            fields["clear"] = "true";
        return fields;
    }

    private SourceConnection Secure => new(_amt.Address, Fields(), _amt.Fingerprint);
    private SourceConnection Plain => new(_plain.Address, Fields(allowed: true), null);
    private static Task<Snapshot> CollectAsync(SourceConnection connection) => new AmtCollector().CollectAsync(connection, Ct);
    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<ChangeRefusedException>(action)).Message;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Reads_the_computer(bool encrypted)
    {
        var snapshot = await CollectAsync(encrypted ? Secure : Plain);
        Assert.Empty(snapshot.Problems);
        Assert.Empty(snapshot.Notes);
        var computer = Assert.Single(snapshot.Devices);
        Assert.Equal((Key, "pve2", "Example", "MINI-PC", "EXAMPLE0080", (Guid?)Guid.Parse(FakeAmt.Id)), (computer.Key, computer.Name, computer.Manufacturer, computer.Model, computer.SerialNumber, computer.SystemId));
        var port = Assert.Single(computer.Interfaces);
        Assert.Equal(("00:00:5e:00:53:80", "192.0.2.80", true), (MacAddress.Format(port.Mac!), port.Addresses.Single().Ip.ToString(), port.IsUp));
        var hardware = computer.Hardware!;
        Assert.Equal(("Example CPU 6C", 32L << 30, true, "1.23", "Intel AMT 12.0.2"), (hardware.Processor, hardware.MemoryBytes, hardware.IsOn, hardware.Bios, hardware.ManagementFirmware));

        var fake = encrypted ? _amt : _plain;
        Assert.Empty(fake.Done);
        Assert.DoesNotContain(FakeAmt.Password, fake.Heard); // only a digest of it
        Assert.DoesNotContain("Basic", fake.Heard);
    }

    [Fact]
    public async Task Without_HTTPS_nothing_is_sent_until_an_Admin_allows_it()
    {
        Assert.Contains("no encryption", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync(Plain with { Fields = Fields() }))).Message);
        await Assert.ThrowsAsync<SourceException>(() => new AmtChanger().PlanAsync(Plain with { Fields = Fields() }, new SetMachinePower(Key, MachinePower.Off), Ct));
        Assert.Empty(_plain.Requests);

        // The permission is only about HTTP. A certificate still has to be the accepted one.
        await Assert.ThrowsAsync<UntrustedSourceException>(() => CollectAsync(new(_amt.Address, Fields(allowed: true), null)));
        Assert.Empty(_amt.Requests);
    }

    [Theory]
    [InlineData("pc.example.com", "https://pc.example.com:16993/")]
    [InlineData("http://192.0.2.80", "http://192.0.2.80:16992/")]
    [InlineData("http://192.0.2.80:16992/logon.htm", "http://192.0.2.80:16992/")]
    [InlineData("192.0.2.80:16992", "http://192.0.2.80:16992/")]
    [InlineData("https://pc.example.com:443", "https://pc.example.com/")]
    [InlineData("ftp://pc.example.com", null)]
    public void Understands_addresses(string text, string? expected) => Assert.Equal(expected, new AmtCollector().ParseAddress(text));

    [Fact]
    public async Task Says_what_is_wrong()
    {
        Assert.Contains("user or password", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync(Secure with { Fields = Fields(password: "wrong") }))).Message);

        _amt.Refused["CIM_Chassis"] = 403;
        var snapshot = await CollectAsync(Secure);
        Assert.Contains("Model and serial number", Assert.Single(snapshot.Notes));
        Assert.True(snapshot.IsComplete);
        _amt.Refused["CIM_Chassis"] = 500;
        Assert.Contains("Model and serial number", Assert.Single((await CollectAsync(Secure)).Problems));

        _amt.Classes["CIM_ComputerSystemPackage"] = ["<h:PlatformGUID>00000000000000000000000000000000</h:PlatformGUID>"];
        Assert.Contains("which computer", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync(Secure))).Message);
        _amt.Classes["CIM_ComputerSystemPackage"] = ["<not closed>"];
        Assert.Contains("like Intel AMT", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync(Secure))).Message);
    }

    [Fact]
    public async Task Turns_off_on_and_resets()
    {
        var changer = new AmtChanger();
        async Task<ChangePlan> MakeAsync(MachinePower to)
        {
            var request = new SetMachinePower(Key, to);
            var plan = await changer.PlanAsync(Plain, request, Ct);
            await using var applied = await changer.ApplyAsync(Plain, request, plan, Ct);
            return plan;
        }

        Assert.True((await changer.PlanAsync(Plain, new SetMachinePower(Key, MachinePower.On), Ct)).IsDone);
        Assert.Equal(new ChangedValue("Power", "On", "Off and on"), Assert.Single((await MakeAsync(MachinePower.Reset)).Values));
        var off = await MakeAsync(MachinePower.Off);
        Assert.Contains("not shut down first", off.Notes[0]);
        Assert.Contains("without encryption", off.Notes[1]);
        Assert.Null(off.Undo);
        Assert.Contains("Turn it on instead", await RefusedAsync(() => MakeAsync(MachinePower.Reset)));
        Assert.Equal("Off", (await MakeAsync(MachinePower.On)).Values[0].Now);
        Assert.Equal([10, 8, 2], _plain.Done);
    }

    [Fact]
    public async Task Leaves_it_alone_when_something_is_not_right()
    {
        var (changer, request) = (new AmtChanger(), new SetMachinePower(Key, MachinePower.Off));
        Assert.Contains("Another computer", await RefusedAsync(() => changer.PlanAsync(Secure, request with { Device = "system/" + Guid.NewGuid() }, Ct)));
        var plan = await changer.PlanAsync(Secure, request, Ct);

        _amt.Power = 8;
        Assert.Contains("no longer as the preview", await RefusedAsync(() => changer.ApplyAsync(Secure, request, plan, Ct)));
        _amt.Power = 99;
        Assert.Contains("state 99", await RefusedAsync(() => changer.PlanAsync(Secure, request, Ct)));
        _amt.Power = 2;
        _amt.Refused["CIM_PowerManagementService"] = 403;
        Assert.Contains("remote control", await RefusedAsync(() => changer.ApplyAsync(Secure, request, plan, Ct)));
        _amt.Refused.Clear();
        _amt.ReturnValue = "4099";
        Assert.Contains("4099", await RefusedAsync(() => changer.ApplyAsync(Secure, request, plan, Ct)));
        _amt.ReturnValue = "2"; // an unknown error: it may have happened
        Assert.IsNotType<ChangeRefusedException>(await Assert.ThrowsAnyAsync<SourceException>(() => changer.ApplyAsync(Secure, request, plan, Ct)));
        Assert.Empty(_amt.Done);

        _amt.ReturnValue = "0";
        _amt.LosesAnswers = true;
        Assert.IsNotType<ChangeRefusedException>(await Assert.ThrowsAnyAsync<SourceException>(() => changer.ApplyAsync(Secure, request, plan, Ct)));
        Assert.Equal([8], _amt.Done); // asked once, and not again

        _amt.Classes["CIM_SoftwareIdentity"] = ["<h:InstanceID>AMT</h:InstanceID><h:VersionString>9.1.0</h:VersionString>"];
        Assert.Contains("12 or newer", await RefusedAsync(() => changer.PlanAsync(Secure, request, Ct)));
    }

    [Fact]
    public async Task From_the_page_with_everything_that_protects()
    {
        await using var app = new NexusApp(postgres.NewDatabase());
        await app.ReadyAsync();
        async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
        }
        async Task SaveAsync(Guid source, Snapshot snapshot)
        {
            await using var scope = app.Services.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(s => s.Id == source, Ct), snapshot, null, DateTimeOffset.UtcNow, Ct);
        }
        var amt = new Source { Name = "AMT", Kind = SourceKind.IntelAmt, Address = _plain.Address, Fields = app.Services.GetRequiredService<SecretVault>().Protect(Fields(allowed: true)), Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        var agent = new Source { Name = "pve2", Kind = SourceKind.Agent, Enabled = true };
        await QueryAsync(db => { db.Sources.AddRange(amt, agent); return db.SaveChangesAsync(Ct); });
        await SaveAsync(amt.Id, await CollectAsync(Plain));
        var host = new Snapshot();
        host.Devices.Add(new("host") { IsWhole = true, Name = "pve2", SystemId = Guid.Parse(FakeAmt.Id), Interfaces = [new("eno1") { Mac = PhysicalAddress.Parse("00005E005380"), Kind = InterfaceKind.Physical }] });
        await SaveAsync(agent.Id, host);

        var device = await QueryAsync(db => db.Devices.Include(d => d.Interfaces).SingleAsync(Ct)); // one, with its agent
        Assert.Equal("eno1", Assert.Single(device.Interfaces).Name);
        var (page, power) = ($"/devices/{device.Id}", $"/devices/{device.Id}/power");
        var (admin, viewer, @operator) = (await app.SignedInAsync(Role.Admin), await app.SignedInAsync(Role.Viewer), await app.SignedInAsync(Role.Operator));
        await TwoFactorTests.TurnOnAsync(admin);
        foreach (var browser in (HttpClient[])[viewer, @operator])
        {
            Assert.Equal("/access-denied", (await browser.GetAsync(power, Ct)).Headers.Location?.AbsolutePath);
            Assert.DoesNotContain(power, await browser.GetStringAsync(page, Ct));
        }
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(power, Ct)).StatusCode); // changes are not allowed yet

        await QueryAsync(db => db.Sources.Where(s => s.Id == amt.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangesEnabled, true), Ct));
        Assert.Contains(power, await admin.GetStringAsync(page, Ct));
        var off = new Dictionary<string, string> { ["to"] = "Off" };
        Assert.Contains("not known where Nexus runs", await (await admin.SubmitAsync(power, off)).TextAsync());

        var nexus = new Device();
        (nexus.Entered.Name, nexus.Entered.Kind) = ("nexus", DeviceKind.Server);
        await QueryAsync(db =>
        {
            db.Devices.Add(nexus);
            db.Protections.Add(new() { DeviceId = nexus.Id, IsNexus = true });
            return db.SaveChangesAsync(Ct);
        });
        // As long as the way to Nexus isn't known, this could be on it.
        await QueryAsync(db => db.Devices.Where(d => d.Id == nexus.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ParentId, device.Id), Ct));
        Assert.Contains("is protected", await (await admin.SubmitAsync(power, off)).TextAsync()); // Nexus runs in it
        Assert.Empty(_plain.Done);
        var guest = new Device { ParentId = device.Id };
        guest.Entered.Name = "database";
        var sw = new Device();
        (sw.Entered.Name, sw.Entered.Kind) = ("switch", DeviceKind.Switch);
        await QueryAsync(async db =>
        {
            await db.Devices.Where(d => d.Id == nexus.Id).ExecuteUpdateAsync(s => s.SetProperty(d => d.ParentId, (Guid?)null), Ct);
            db.Devices.AddRange(guest, sw);
            db.Links.AddRange(new Link { DeviceId = nexus.Id, UplinkId = sw.Id }, new Link { DeviceId = device.Id, UplinkId = sw.Id });
            return await db.SaveChangesAsync(Ct);
        });

        // AMT still answers when it is off, but what Nexus also reaches through its system doesn't.
        var proxmox = new Source { Name = "cluster", Kind = SourceKind.Proxmox, Address = "https://192.0.2.80:8006/", Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db =>
        {
            db.Sources.Add(proxmox);
            db.Records.Add(new() { SourceId = proxmox.Id, Key = "node/pve2", DeviceId = device.Id, Pinned = true, Facts = new("node/pve2") { IsWhole = true, Name = "pve2" } });
            return db.SaveChangesAsync(Ct);
        });
        Assert.Contains("pve2 is protected: Nexus reaches it", await (await admin.SubmitAsync(power, off)).TextAsync());
        await QueryAsync(db => db.Sources.Where(s => s.Id == proxmox.Id).ExecuteDeleteAsync(Ct));

        var proposed = await admin.SubmitAsync(power, off);
        Assert.True(proposed.StatusCode == HttpStatusCode.Redirect, await proposed.TextAsync());
        var url = proposed.Headers.Location!.ToString();
        var html = WebUtility.HtmlDecode(await admin.GetStringAsync(url, Ct));
        Assert.Contains("Cut the power of pve2", html);
        Assert.Contains("database runs in it and stops too", html);
        Assert.Contains("without encryption", html);
        Assert.Empty(_plain.Done); // only a preview

        await admin.SubmitAsync(url, new() { ["password"] = NexusApp.Password }, "?handler=Confirm");
        var id = Guid.Parse(url.Split('/')[^1]);
        Change? change = null;
        for (var i = 0; i < 100 && change?.Outcome is null or ChangeOutcome.Running or ChangeOutcome.Proposed; i++)
        {
            change = await QueryAsync(db => db.Changes.AsNoTracking().SingleAsync(c => c.Id == id, Ct));
            await Task.Delay(50, Ct);
        }
        Assert.Equal((ChangeOutcome.Applied, null), (change!.Outcome, change.Undo));
        Assert.Equal([8], _plain.Done);
    }
}
