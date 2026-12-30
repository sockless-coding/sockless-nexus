using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Redfish;

/// <summary>Turns a server on or off, or resets it, and nothing else. See ComputerSystem.Reset in the schemas of DMTF.</summary>
public sealed class RedfishChanger : IChanger
{
    public SourceKind Kind => SourceKind.Redfish;
    public string[] Steps =>
    [
        "On the management page of the server, give the user of Nexus the role Operator. One that can only read may not do this, and no more is needed.",
        "Under Protected paths, enter where Nexus runs. Until then, nothing is turned off.",
        "Nexus only turns the server on or off, or resets it. The BMC itself has to say that it can do that. Some makers ask for a licence.",
    ];
    public string Safety => "Nexus asks once and doesn't repeat it. Turning off and resetting are immediate, and can't be taken back.";
    public TimeSpan Settles => TimeSpan.FromSeconds(30);

    public bool Can(ChangeRequest request) => request is SetMachinePower;

    public async Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        using var session = new RedfishSession(connection);
        return (await ReadAsync(session, (SetMachinePower)request, ct)).Plan;
    }

    private static async Task<(ChangePlan Plan, string Target, string ResetType)> ReadAsync(RedfishSession session, SetMachinePower change, CancellationToken ct)
    {
        var found = (await session.ReadServersAsync(ct)).FindAll(s => RedfishSession.Identify(s).Key == change.Device);
        if (found is not [var system])
            throw new ChangeRefusedException(found.Count == 0 ? "Another server answers at this address now." : "More than one server here has the same id.");
        var plan = MachinePowerPlan.Make(system.Text("PowerState") switch
        {
            "On" => "On",
            "Off" => "Off",
            "PoweringOn" or "PoweringOff" => throw new ChangeRefusedException("It is being turned on or off right now. Try again in a minute."),
            var other => throw new ChangeRefusedException($"Nexus doesn't know what its state {RedfishSession.Clean(other) ?? "\"nothing\""} means."),
        }, change.To);

        if (system.Field("Actions")?.Field("#ComputerSystem.Reset") is not { } action || RedfishSession.Path(action.Text("target")) is not { } target)
            throw new ChangeRefusedException("The BMC doesn't offer this. It may need a licence, or newer software.");
        var can = await ReadPossibleAsync(session, action, ct);
        string[] wanted = change.To switch { MachinePower.On => ["On", "ForceOn"], MachinePower.Off => ["ForceOff"], _ => ["ForceRestart"] };
        if (Array.Find(wanted, can.Contains) is not { } type)
            throw new ChangeRefusedException("The BMC doesn't say that it can do this.");
        return (plan, target, type);
    }

    /// <summary>With the action itself, or on a page of its own.</summary>
    private static async Task<HashSet<string>> ReadPossibleAsync(RedfishSession session, JsonElement action, CancellationToken ct)
    {
        var values = action.Items("ResetType@Redfish.AllowableValues");
        if (action.Field("ResetType@Redfish.AllowableValues") is null && RedfishSession.Path(action.Text("@Redfish.ActionInfo")) is { } info)
            values = (await session.Http.GetAsync(info, ct)).Items("Parameters").Where(p => p.Text("Name") == "ResetType").SelectMany(p => p.Items("AllowableValues"));
        return [.. values.Where(v => v.ValueKind == JsonValueKind.String).Select(v => v.GetString()!)];
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        using var session = new RedfishSession(connection);
        (ChangePlan Plan, string Target, string ResetType) now;
        try
        {
            now = await ReadAsync(session, (SetMachinePower)request, ct);
        }
        catch (SourceException e) when (e is not ChangeRefusedException)
        {
            throw new ChangeRefusedException(e.Message, e); // so far it was only read
        }
        if (!now.Plan.IsSameAs(plan.Values))
            throw new ChangeRefusedException("It is no longer as the preview showed.");

        using var message = new HttpRequestMessage(HttpMethod.Post, now.Target) { Content = JsonContent.Create(new { now.ResetType }, options: JsonSerializerOptions.Default) };
        await message.Content.LoadIntoBufferAsync(ct); // with a length: small web servers don't all understand chunks
        try
        {
            await session.Http.SendForBytesAsync(message, ct); // what it says about it differs per maker
        }
        catch (HttpStatusException e) when (e.Status is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        {
            throw new ChangeRefusedException("The BMC refused it. Does the user of Nexus have the role Operator, and does the BMC need a licence for this?", e);
        }
        catch (HttpStatusException e) when ((int)e.Status is >= 400 and < 500 and not 408)
        {
            throw new ChangeRefusedException($"The BMC refused it ({(int)e.Status}).", e);
        }
        return new DoneAction();
    }
}
