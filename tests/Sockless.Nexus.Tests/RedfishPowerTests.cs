using System.Net;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Fakes;
using Sockless.Nexus.Integrations.Redfish;

namespace Sockless.Nexus.Tests;

/// <summary>Turning a server on and off through its BMC. What protects a computer is the same as in <see cref="IntelAmtTests"/>.</summary>
public sealed class RedfishPowerTests(PostgresFixture postgres) : IAsyncLifetime
{
    private const string Key = "system/11111111-2222-3333-4444-00005e005370";
    private static readonly Dictionary<string, string> Fields = new() { ["user"] = FakeRedfish.User, ["password"] = FakeRedfish.Password };
    private readonly FakeRedfish _bmc = new();
    private readonly RedfishChanger _changer = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync() => await _bmc.StartAsync();
    public async ValueTask DisposeAsync() => await _bmc.DisposeAsync();

    private SourceConnection Connection => new(_bmc.Address, Fields, _bmc.Fingerprint);
    private JsonNode Server => _bmc.Pages[FakeRedfish.System];
    private JsonNode Action => Server["Actions"]!["#ComputerSystem.Reset"]!;
    private Task<ChangePlan> PlanAsync(MachinePower to, string key = Key) => _changer.PlanAsync(Connection, new SetMachinePower(key, to), Ct);
    private static async Task<string> RefusedAsync(Func<Task> action) => (await Assert.ThrowsAsync<ChangeRefusedException>(action)).Message;

    private async Task ApplyAsync(MachinePower to, ChangePlan? plan = null)
    {
        await using var applied = await _changer.ApplyAsync(Connection, new SetMachinePower(Key, to), plan ?? await PlanAsync(to), Ct);
    }

    [Fact]
    public async Task Turns_off_on_and_resets()
    {
        Assert.True((await PlanAsync(MachinePower.On)).IsDone);
        var off = await PlanAsync(MachinePower.Off);
        Assert.Equal(new ChangedValue("Power", "On", "Off"), Assert.Single(off.Values));
        Assert.Contains("not shut down first", Assert.Single(off.Notes));
        Assert.Null(off.Undo);
        Assert.DoesNotContain(_bmc.Requests, r => r.StartsWith("POST", StringComparison.Ordinal)); // only a preview

        await ApplyAsync(MachinePower.Reset);
        await ApplyAsync(MachinePower.Off);
        Assert.Contains("Turn it on instead", await RefusedAsync(() => PlanAsync(MachinePower.Reset)));
        await ApplyAsync(MachinePower.On);
        Assert.Equal(["ForceRestart", "ForceOff", "On"], _bmc.Done);
    }

    [Fact]
    public async Task Only_does_what_the_BMC_says_it_can()
    {
        // Some keep the list on a page of its own.
        ((JsonObject)Action).Remove("ResetType@Redfish.AllowableValues");
        Assert.Contains("doesn't say", await RefusedAsync(() => PlanAsync(MachinePower.Off)));
        Action["@Redfish.ActionInfo"] = "/redfish/v1/Systems/1/ResetActionInfo";
        _bmc.Pages["/redfish/v1/Systems/1/ResetActionInfo"] = JsonNode.Parse("""{ "Parameters": [ { "Name": "ResetType", "AllowableValues": [ "ForceOn", "ForceOff" ] } ] }""")!;
        await ApplyAsync(MachinePower.Off);
        await ApplyAsync(MachinePower.On);
        Assert.Equal(["ForceOff", "ForceOn"], _bmc.Done);
        Assert.Contains("doesn't say", await RefusedAsync(() => PlanAsync(MachinePower.Reset)));

        // The password goes along, so never to another address.
        Action["target"] = "https://192.0.2.99/redfish/v1/Systems/1/Actions/ComputerSystem.Reset";
        Assert.Contains("doesn't offer", await RefusedAsync(() => PlanAsync(MachinePower.Off)));
        ((JsonObject)Server).Remove("Actions");
        Assert.Contains("doesn't offer", await RefusedAsync(() => PlanAsync(MachinePower.Off)));
    }

    [Fact]
    public async Task Leaves_it_alone_when_something_is_not_right()
    {
        Assert.Contains("Another server", await RefusedAsync(() => PlanAsync(MachinePower.Off, "system/" + Guid.NewGuid())));
        var plan = await PlanAsync(MachinePower.Off);
        Server["PowerState"] = "Off";
        Assert.Contains("no longer as the preview", await RefusedAsync(() => ApplyAsync(MachinePower.Off, plan)));
        Server["PowerState"] = "PoweringOn";
        Assert.Contains("right now", await RefusedAsync(() => PlanAsync(MachinePower.Off)));
        Server["PowerState"] = null;
        Assert.Contains("doesn't know", await RefusedAsync(() => PlanAsync(MachinePower.Off)));
        Server["PowerState"] = "On";

        _bmc.Refused[FakeRedfish.Reset] = 403;
        Assert.Contains("role Operator", await RefusedAsync(() => ApplyAsync(MachinePower.Off, plan)));
        _bmc.Refused[FakeRedfish.Reset] = 409;
        Assert.Contains("409", await RefusedAsync(() => ApplyAsync(MachinePower.Off, plan)));
        _bmc.Refused[FakeRedfish.Reset] = 500; // it may have happened
        Assert.IsNotType<ChangeRefusedException>(await Assert.ThrowsAnyAsync<SourceException>(() => ApplyAsync(MachinePower.Off, plan)));
        Assert.Empty(_bmc.Done);

        _bmc.Refused.Clear();
        _bmc.LosesAnswers = true;
        Assert.IsNotType<ChangeRefusedException>(await Assert.ThrowsAnyAsync<SourceException>(() => ApplyAsync(MachinePower.Off, plan)));
        Assert.Equal(["ForceOff"], _bmc.Done); // asked once, and not again
    }

    [Fact]
    public async Task From_the_page()
    {
        await using var app = new NexusApp(postgres.NewDatabase());
        await app.ReadyAsync();
        async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
        {
            await using var scope = app.Services.CreateAsyncScope();
            return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
        }
        Server["PowerState"] = "Off";
        var source = new Source { Name = "BMC", Kind = SourceKind.Redfish, Address = _bmc.Address, Pin = _bmc.Fingerprint, Fields = app.Services.GetRequiredService<SecretVault>().Protect(Fields), Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        await using (var scope = app.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            await CollectionRunner.SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), await db.Sources.SingleAsync(Ct), await new RedfishCollector().CollectAsync(Connection, Ct), null, DateTimeOffset.UtcNow, Ct);
        }
        var power = $"/devices/{(await QueryAsync(db => db.Devices.SingleAsync(Ct))).Id}/power";
        var (admin, @operator) = (await app.SignedInAsync(Role.Admin), await app.SignedInAsync(Role.Operator));
        await TwoFactorTests.TurnOnAsync(admin);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync(power, Ct)).StatusCode); // changes are not allowed yet
        await QueryAsync(db => db.Sources.ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangesEnabled, true), Ct));
        Assert.Equal("/access-denied", (await @operator.GetAsync(power, Ct)).Headers.Location?.AbsolutePath);

        // Turning on takes nothing away, so it needs no protected paths.
        var proposed = await admin.SubmitAsync(power, new() { ["to"] = "On" });
        Assert.True(proposed.StatusCode == HttpStatusCode.Redirect, await proposed.TextAsync());
        var url = proposed.Headers.Location!.ToString();
        Assert.Empty(_bmc.Done);
        await admin.SubmitAsync(url, new() { ["password"] = NexusApp.Password }, "?handler=Confirm");
        Change? change = null;
        for (var i = 0; i < 100 && change?.Outcome is null or ChangeOutcome.Running or ChangeOutcome.Proposed; i++)
        {
            change = await QueryAsync(db => db.Changes.AsNoTracking().SingleAsync(Ct));
            await Task.Delay(50, Ct);
        }
        Assert.Equal(ChangeOutcome.Applied, change!.Outcome);
        Assert.Equal(["On"], _bmc.Done);
        Assert.Contains("not known where Nexus runs", await (await admin.SubmitAsync(power, new() { ["to"] = "Off" })).TextAsync());
    }
}
