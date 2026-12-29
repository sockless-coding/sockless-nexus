using System.Net;
using System.Reflection;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Tests;

/// <summary>A device in memory that can go wrong at every step.</summary>
public sealed class FakeChanger : IChanger
{
    public string? Description { get; set; } = "old";
    public bool IsOn { get; set; } = true;

    /// <summary>Where it goes wrong: plan, refuse, lose-before, lose-after, wrong, verify, keep, undo.</summary>
    public HashSet<string> Trouble { get; } = [];
    public List<string> Log { get; } = [];
    public TaskCompletionSource? Hold { get; set; }

    public SourceKind Kind => SourceKind.Juniper;
    public string[] Steps => ["Give it rights."];
    public string Safety => "It takes care of itself.";
    public TimeSpan Settles => TimeSpan.FromHours(1);
    public bool Can(ChangeRequest request) => true;

    public Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        Log.Add("plan");
        if (Trouble.Contains("plan") || (Trouble.Contains("verify") && Log.Contains("apply")))
            throw new SourceException("It can't be reached.");
        return Task.FromResult<ChangePlan>(request switch
        {
            SetPortDescription change => new([new("Description", Description, change.Description)], change with { Description = Description }, []),
            SetPortEnabled change => new([new("Port", IsOn ? "On" : "Off", change.Enabled ? "On" : "Off")], change with { Enabled = IsOn }, []),
            SetReservation change => new([new("Fixed address", null, change.Value?.Ip)], change with { Value = null }, []),
            _ => throw new NotSupportedException(),
        });
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        Log.Add("apply");
        if (Hold is not null)
            await Hold.Task;
        if (Trouble.Contains("refuse"))
            throw new ChangeRefusedException("No, thank you.");
        if (Trouble.Contains("lose-before"))
            throw new SourceException("The line went dead.");
        var (description, isOn) = (Description, IsOn);
        if (request is SetPortDescription change)
            Description = Trouble.Contains("wrong") ? "garbage" : change.Description;
        if (request is SetPortEnabled turn)
            IsOn = turn.Enabled;
        if (Trouble.Contains("lose-after"))
            throw new InvalidOperationException("secret detail");
        return new Applied(this, () => (Description, IsOn) = (description, isOn));
    }

    private sealed class Applied(FakeChanger device, Action undo) : IAppliedChange
    {
        public Task KeepAsync(CancellationToken ct) => Do("keep", () => { });
        public Task UndoAsync(CancellationToken ct) => Do("undo", undo);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        private Task Do(string step, Action action)
        {
            device.Log.Add(step);
            if (device.Trouble.Contains(step))
                throw new SourceException($"{step} failed.");
            action();
            return Task.CompletedTask;
        }
    }
}

/// <summary>The path from a form to a changed device, and everything that can stop it.</summary>
public sealed class ChangeTests : IAsyncDisposable
{
    private readonly FakeChanger _device = new();
    private readonly Dictionary<string, string> _settings = []; // read when the app starts
    private readonly NexusApp _app;
    private readonly Source _source = new() { Name = "core switch", Kind = SourceKind.Juniper, Address = "ssh://192.0.2.2:830/", Enabled = true, ChangesEnabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
    private readonly Device _switch = new(), _server = new(), _desk = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ChangeTests(PostgresFixture postgres) => _app = new(postgres.NewDatabase(), _settings, s =>
    {
        s.RemoveAll<IChanger>();
        s.AddSingleton<IChanger>(_device);
    });

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private NetworkInterface Port(int number) => _switch.Interfaces[number];
    private string PortUrl(int number) => $"/devices/{_switch.Id}/ports/{Port(number).Id}/change";
    private Task<Change> LastAsync() => QueryAsync(db => db.Changes.AsNoTracking().OrderByDescending(c => c.ProposedAt).FirstAsync(Ct));

    /// <summary>A switch with Nexus on port 0, a desk on port 1 and nothing on port 2.</summary>
    private async Task SetUpAsync(bool knowsNexus = true)
    {
        await _app.ReadyAsync();
        (_switch.Entered.Name, _switch.Entered.Kind) = ("sw", DeviceKind.Switch);
        for (var i = 0; i < 3; i++)
            _switch.Interfaces.Add(new() { DeviceId = _switch.Id, Name = $"ge-0/0/{i}", SourceId = _source.Id, IsUp = i < 2, IsEnabled = true });
        foreach (var (device, name, last) in new[] { (_server, "server", "01"), (_desk, "desk", "02") })
        {
            device.Entered.Name = name;
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = "eth0", Mac = MacAddress.Parse($"00:00:5e:00:53:{last}") });
        }
        await QueryAsync(async db =>
        {
            db.Sources.Add(_source);
            db.Devices.AddRange(_switch, _server, _desk);
            db.Records.Add(new() { SourceId = _source.Id, Key = "sw", DeviceId = _switch.Id, Facts = new("sw") { IsWhole = true, Vlans = [new(10, "main"), new(20, "iot")] } });
            db.Links.AddRange(new Link { DeviceId = _server.Id, UplinkId = _switch.Id, UplinkInterfaceId = Port(0).Id }, new Link { DeviceId = _desk.Id, UplinkId = _switch.Id, UplinkInterfaceId = Port(1).Id });
            if (knowsNexus)
                db.Protections.Add(new() { DeviceId = _server.Id, IsNexus = true });
            db.Runs.Add(new() { SourceId = _source.Id, StartedAt = DateTimeOffset.UtcNow, EndedAt = DateTimeOffset.UtcNow, Outcome = RunOutcome.Complete });
            return await db.SaveChangesAsync(Ct);
        });
    }

    private async Task<HttpClient> AdminAsync(string? name = null)
    {
        var admin = await _app.SignedInAsync(Role.Admin, name);
        await TwoFactorTests.TurnOnAsync(admin);
        return admin;
    }

    /// <summary>Fills in the form, and gives the address of the preview.</summary>
    private async Task<string> ProposeAsync(HttpClient admin, string description = "new", int port = 1)
    {
        var response = await admin.SubmitAsync(PortUrl(port), new() { ["description"] = description }, "?handler=Description");
        Assert.True(response.StatusCode == HttpStatusCode.Redirect, await response.TextAsync());
        return response.Headers.Location!.ToString();
    }

    private static Task<HttpResponseMessage> ConfirmAsync(HttpClient admin, string url, string? password = null) => admin.SubmitAsync(url, password is null ? [] : new() { ["password"] = password }, "?handler=Confirm");

    private async Task<(ChangeOutcome Outcome, string? Message)> MakeAsync(HttpClient admin)
    {
        await ConfirmAsync(admin, await ProposeAsync(admin));
        var change = await LastAsync();
        return (change.Outcome, change.Message);
    }

    [Fact]
    public async Task A_change_is_previewed_confirmed_verified_recorded_and_undone()
    {
        await SetUpAsync();
        var admin = await AdminAsync("jo");
        var url = await ProposeAsync(admin, "new <b>");
        var preview = await admin.GetStringAsync(url, Ct);
        Assert.Contains("<del>old</del>", preview);
        Assert.Contains("<ins>new &lt;b&gt;</ins>", preview);
        Assert.Contains("ge-0/0/1: desk is connected.", preview);
        Assert.Contains("It takes care of itself.", preview);
        Assert.Contains(">Change the description of ge-0/0/1</button>", preview);
        Assert.Equal(("old", "plan"), (_device.Description, string.Join(' ', _device.Log)));

        Assert.Equal(url, (await ConfirmAsync(admin, url)).Headers.Location?.ToString());
        Assert.Contains("The change was made", await admin.GetStringAsync(url, Ct));
        Assert.Equal(("new <b>", "plan plan apply plan keep"), (_device.Description, string.Join(' ', _device.Log)));
        Assert.Contains("already confirmed", await (await admin.SubmitAsync(url, [], "?handler=Confirm")).TextAsync());

        var audit = await QueryAsync(db => db.Audit.Where(a => a.Action.StartsWith("change.")).OrderBy(a => a.Id).ToListAsync(Ct));
        Assert.Equal(["change.confirmed jo sw", "change.applied jo sw"], audit.Select(a => $"{a.Action} {a.Actor} {a.Target}"));
        Assert.Contains("old", audit[1].Before);
        Assert.True((await QueryAsync(db => db.Sources.SingleAsync(Ct))).NextRunAt < DateTimeOffset.UtcNow.AddHours(5)); // read again, so that the inventory follows

        var undo = (await admin.SubmitAsync(url, [], "?handler=Undo")).Headers.Location!.ToString();
        await ConfirmAsync(admin, undo);
        Assert.Equal("old", _device.Description);
        Assert.Contains(url, await admin.GetStringAsync(undo, Ct));
        var viewer = await _app.SignedInAsync(Role.Viewer);
        foreach (var page in (string[])[$"/devices/{_switch.Id}", $"/changes?device={_switch.Id}", "/changes"])
            Assert.Contains(url, await viewer.GetStringAsync(page, Ct));
    }

    [Theory]
    [InlineData("refuse", ChangeOutcome.Failed, "Nothing was changed. No, thank you.", "old")]
    [InlineData("lose-before", ChangeOutcome.Unknown, "Contact was lost while the change was being made. The line went dead.", "old")]
    [InlineData("lose-after", ChangeOutcome.Unknown, "Contact was lost while the change was being made. The details are in the log of Nexus.", "new")]
    [InlineData("wrong", ChangeOutcome.Undone, "The device accepted the change, but reading it back showed something else. The old settings are back.", "old")]
    [InlineData("wrong undo", ChangeOutcome.Unknown, "The device accepted the change, but reading it back showed something else. Undoing it failed too. undo failed.", "garbage")]
    [InlineData("verify", ChangeOutcome.Unknown, "The change could not be read back. It can't be reached. Undoing it failed too. It can't be reached.", "old")]
    [InlineData("keep", ChangeOutcome.Unknown, "The change was made, but the last step failed. keep failed.", "new")]
    public async Task Whatever_goes_wrong_is_said_as_it_is(string trouble, ChangeOutcome outcome, string message, string description)
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        _device.Trouble.UnionWith(trouble.Split(' '));
        Assert.Equal((outcome, message), await MakeAsync(admin));
        Assert.Equal(description, _device.Description);
        Assert.Single(_device.Log, "apply"); // never twice
    }

    [Fact]
    public async Task Nothing_happens_when_the_device_changed_since_the_preview_or_is_gone()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        var url = await ProposeAsync(admin);
        _device.Description = "someone else was here";
        await ConfirmAsync(admin, url);
        Assert.Contains("no longer what the preview showed", (await LastAsync()).Message);

        // A new look, with the same wish.
        var again = (await admin.SubmitAsync(url, [], "?handler=Again")).Headers.Location!.ToString();
        Assert.Contains("someone else was here", await admin.GetStringAsync(again, Ct));
        _device.Trouble.Add("plan");
        await ConfirmAsync(admin, again);
        Assert.Equal((ChangeOutcome.Failed, "Nothing was changed. It can't be reached."), ((await LastAsync()).Outcome, (await LastAsync()).Message));
        Assert.DoesNotContain("apply", _device.Log);
        Assert.Contains("can't be reached", await (await admin.SubmitAsync(PortUrl(1), new() { ["description"] = "x" }, "?handler=Description")).TextAsync());
    }

    [Theory]
    [InlineData("new", ChangeOutcome.Applied)]
    [InlineData("old", ChangeOutcome.Undone)]
    [InlineData("other", ChangeOutcome.Failed)]
    public async Task An_unknown_outcome_is_found_out_later_and_blocks_until_then(string found, ChangeOutcome outcome)
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        _device.Trouble.Add("lose-before");
        Assert.Equal(ChangeOutcome.Unknown, (await MakeAsync(admin)).Outcome);
        var first = await LastAsync();
        _device.Trouble.Clear();
        Assert.Contains("is not known yet", await (await ConfirmAsync(admin, await ProposeAsync(admin, "another"))).TextAsync());

        _device.Description = found;
        var changer = _app.Services.GetRequiredService<DeviceChanger>();
        async Task<ChangeOutcome> AfterAsync(TimeSpan time)
        {
            await changer.FollowAsync(ChangeOutcome.Unknown, Ct, DateTimeOffset.UtcNow + time);
            return await QueryAsync(db => db.Changes.Where(c => c.Id == first.Id).Select(c => c.Outcome).SingleAsync(Ct));
        }
        Assert.Equal(ChangeOutcome.Unknown, await AfterAsync(TimeSpan.FromMinutes(59))); // the device may still take it back
        _device.Trouble.Add("plan");
        Assert.Equal(ChangeOutcome.Unknown, await AfterAsync(TimeSpan.FromMinutes(61))); // out of reach
        _device.Trouble.Clear();
        Assert.Equal(outcome, await AfterAsync(TimeSpan.FromMinutes(61)));
        Assert.Single(_device.Log, "apply");
    }

    [Fact]
    public async Task One_at_a_time_and_a_stopped_nexus_does_not_know()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        var (first, second) = (await ProposeAsync(admin), await ProposeAsync(admin, "second"));
        _device.Hold = new();
        var confirming = ConfirmAsync(admin, first);
        for (var i = 0; i < 100 && !_device.Log.Contains("apply"); i++)
            await Task.Delay(50, Ct);
        Assert.Contains("Another change to the same system", await (await ConfirmAsync(admin, second)).TextAsync());
        Assert.Contains("every 2s", await admin.GetStringAsync(first, Ct));
        _device.Hold.SetResult();
        await confirming;
        Assert.Equal("new", _device.Description);

        await QueryAsync(db => db.Changes.ExecuteUpdateAsync(c => c.SetProperty(x => x.Outcome, ChangeOutcome.Running), Ct));
        await _app.Services.GetRequiredService<DeviceChanger>().FollowAsync(ChangeOutcome.Running, Ct);
        Assert.Contains("Nexus was stopped", (await LastAsync()).Message);
    }

    [Fact]
    public async Task Risky_changes_ask_for_the_password_and_keep_off_protected_ports()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        var off = new Dictionary<string, string> { ["enabled"] = "false" };
        Assert.Contains("ge-0/0/0 is protected", await (await admin.SubmitAsync(PortUrl(0), off, "?handler=Enabled")).TextAsync());
        await ProposeAsync(admin, port: 0); // its description may change
        Assert.Contains("at least one VLAN", await (await admin.SubmitAsync(PortUrl(1), [], "?handler=Vlans")).TextAsync());

        var url = (await admin.SubmitAsync(PortUrl(1), off, "?handler=Enabled")).Headers.Location!.ToString();
        Assert.Contains("The password is wrong", await (await ConfirmAsync(admin, url, "guess")).TextAsync());
        Assert.True(_device.IsOn);
        // Protected between the preview and the confirmation.
        var protection = new Protection { DeviceId = _switch.Id, InterfaceId = Port(1).Id };
        await QueryAsync(db => { db.Protections.Add(protection); return db.SaveChangesAsync(Ct); });
        Assert.Contains("Protected by an Admin", await (await ConfirmAsync(admin, url, NexusApp.Password)).TextAsync());
        await QueryAsync(db => db.Protections.Where(p => p.Id == protection.Id).ExecuteDeleteAsync(Ct));
        await ConfirmAsync(admin, url, NexusApp.Password);
        Assert.False(_device.IsOn);

        var on = new Dictionary<string, string> { ["enabled"] = "true" };
        await QueryAsync(db => db.Runs.ExecuteUpdateAsync(r => r.SetProperty(x => x.EndedAt, DateTimeOffset.UtcNow.AddHours(-3)), Ct));
        Assert.Contains("too old", await (await admin.SubmitAsync(PortUrl(1), on, "?handler=Enabled")).TextAsync());
        await QueryAsync(db => db.Protections.ExecuteDeleteAsync(Ct));
        Assert.Contains("not known where Nexus runs", await (await admin.SubmitAsync(PortUrl(1), on, "?handler=Enabled")).TextAsync());
    }

    [Fact]
    public async Task The_address_of_nexus_itself_stays()
    {
        await SetUpAsync();
        var admin = await AdminAsync();
        Dictionary<string, string> Form(string last, string ip = "192.0.2.77") => new() { ["Input.Mac"] = "00:00:5e:00:53:" + last, ["Input.Ip"] = ip, ["Input.HostName"] = "x" };
        Assert.Contains("server is protected", await (await admin.SubmitAsync($"/devices/{_server.Id}/reservation", Form("01"))).TextAsync());
        Assert.Contains("doesn't have this MAC", await (await admin.SubmitAsync($"/devices/{_desk.Id}/reservation", Form("01"))).TextAsync());
        Assert.Contains("Enter an IPv4", await (await admin.SubmitAsync($"/devices/{_desk.Id}/reservation", Form("02", "77"))).TextAsync());
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync($"/devices/{_desk.Id}/reservation", Form("02"))).StatusCode);
        Assert.Contains("desk moves to 192.0.2.77", string.Join(' ', (await LastAsync()).Affected));
    }

    [Fact]
    public async Task Only_admins_with_two_factors_and_only_where_it_is_allowed()
    {
        await SetUpAsync();
        var admin = await AdminAsync("jo");
        var url = await ProposeAsync(admin);

        foreach (var role in (Role[])[Role.Viewer, Role.Operator])
        {
            var browser = await _app.SignedInAsync(role);
            Assert.DoesNotContain("/change\"", await browser.GetStringAsync($"/devices/{_switch.Id}", Ct));
            foreach (var page in (string[])[PortUrl(1), $"/devices/{_desk.Id}/reservation"])
                Assert.Equal("/access-denied", (await browser.GetAsync(page, Ct)).Headers.Location?.AbsolutePath);
            foreach (var handler in (string[])["Confirm", "Undo", "Again"])
                Assert.Equal((handler, "/access-denied"), (handler, (await browser.SubmitAsync(url, [], "?handler=" + handler)).Headers.Location?.AbsolutePath));
        }
        var other = await AdminAsync("kim");
        Assert.Contains("jo made this preview", await (await ConfirmAsync(other, url)).TextAsync());
        var without = await _app.SignedInAsync(Role.Admin);
        Assert.Contains("two-factor", await (await without.SubmitAsync(PortUrl(1), new() { ["description"] = "x" }, "?handler=Description")).TextAsync());

        // Turned off for the source, then on again.
        var source = $"/sources/{_source.Id}";
        await admin.SubmitAsync(source, [], "?handler=StopChanges");
        Assert.Contains("not turned on", await (await ConfirmAsync(admin, url)).TextAsync());
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(PortUrl(1), Ct)).StatusCode);
        Assert.Contains("two-factor", await (await without.SubmitAsync(source, new() { ["password"] = NexusApp.Password }, "?handler=AllowChanges")).TextAsync());
        Assert.Contains("password is wrong", await (await admin.SubmitAsync(source, new() { ["password"] = "guess" }, "?handler=AllowChanges")).TextAsync());
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Operator)).SubmitAsync(source, [], "?handler=AllowChanges")).Headers.Location?.AbsolutePath);
        Assert.False((await QueryAsync(db => db.Sources.SingleAsync(Ct))).ChangesEnabled);
        await admin.SubmitAsync(source, new() { ["password"] = NexusApp.Password }, "?handler=AllowChanges");
        await ConfirmAsync(admin, url);
        Assert.Equal("new", _device.Description);
    }

    [Fact]
    public async Task Two_factor_can_be_turned_off_but_not_the_other_checks()
    {
        _settings["Nexus:ChangesNeedTwoFactor"] = "false";
        await SetUpAsync();
        var admin = await _app.SignedInAsync(Role.Admin, "jo");
        var source = $"/sources/{_source.Id}";
        await admin.SubmitAsync(source, [], "?handler=StopChanges");
        Assert.Contains("password is wrong", await (await admin.SubmitAsync(source, new() { ["password"] = "guess" }, "?handler=AllowChanges")).TextAsync());
        Assert.Equal("/access-denied", (await (await _app.SignedInAsync(Role.Operator)).SubmitAsync(source, [], "?handler=AllowChanges")).Headers.Location?.AbsolutePath);
        Assert.False((await QueryAsync(db => db.Sources.SingleAsync(Ct))).ChangesEnabled);

        await admin.SubmitAsync(source, new() { ["password"] = NexusApp.Password }, "?handler=AllowChanges");
        await ConfirmAsync(admin, await ProposeAsync(admin));
        Assert.Equal("new", _device.Description);

        // An account from a provider has no password that Nexus could check.
        await QueryAsync(db => db.Users.Where(u => u.UserName == "jo").ExecuteUpdateAsync(u => u.SetProperty(x => x.PasswordHash, (string?)null), Ct));
        Assert.Contains("local Admin account", await (await admin.SubmitAsync(PortUrl(1), new() { ["description"] = "x" }, "?handler=Description")).TextAsync());
        Assert.Contains("local Admin account", await (await admin.SubmitAsync(source, [], "?handler=AllowChanges")).TextAsync());
    }

    [Fact]
    public void Only_the_device_changer_can_reach_what_changes_devices()
    {
        var types = typeof(IChanger).Assembly.GetTypes();
        Assert.DoesNotContain(types, t => t.IsAssignableTo(typeof(ICollector)) && t.IsAssignableTo(typeof(IChanger)));
        const BindingFlags all = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        // Whoever gets a changer in the constructor could use it.
        var holders = types.Where(t => t.GetConstructors(all).SelectMany(c => c.GetParameters()).Any(p => p.ParameterType.IsAssignableTo(typeof(IChanger)) || p.ParameterType.GetGenericArguments().Any(a => a.IsAssignableTo(typeof(IChanger)))));
        Assert.Equal([typeof(DeviceChanger)], holders.Where(t => !t.IsNested));
        // And only pages get the device changer: no schedule, collector or reconciler.
        Assert.All(types.Where(t => !t.IsNested && t != typeof(DeviceChanger) && t.GetConstructors(all).SelectMany(c => c.GetParameters()).Any(p => p.ParameterType == typeof(DeviceChanger))), t => Assert.True(t.IsAssignableTo(typeof(PageModel)), t.Name));
    }
}
