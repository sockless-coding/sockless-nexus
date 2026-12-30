using System.Net;
using System.Xml.Linq;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.IntelAmt;

/// <summary>Turns a computer on or off, or resets it, and nothing else. See go-wsman-messages of Intel, cim/power.</summary>
public sealed class AmtChanger : IChanger
{
    /// <summary>The first version of which answers were recorded. AMT itself says which of these it can do.</summary>
    private const int Oldest = 12;
    private const string Service = AmtSession.Cim + "CIM_PowerManagementService", Computer = AmtSession.Cim + "CIM_ComputerSystem";

    public SourceKind Kind => SourceKind.IntelAmt;
    public string[] Steps =>
    [
        "On the page of AMT, also give the user of Nexus the right to remote control.",
        "Under Protected paths, enter where Nexus runs. Until then, nothing is turned off.",
        "Nexus only turns the computer on or off, or resets it. AMT has to be version 12 or newer.",
        "Without HTTPS, somebody in the same network could change what Nexus asks for.",
    ];
    public string Safety => "Nexus asks once and doesn't repeat it. Turning off and resetting are immediate, and can't be taken back.";
    public TimeSpan Settles => TimeSpan.FromSeconds(30);

    public bool Can(ChangeRequest request) => request is SetMachinePower;

    public async Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        using var amt = new AmtSession(connection);
        return await PlanAsync(amt, connection, (SetMachinePower)request, ct);
    }

    private static async Task<ChangePlan> PlanAsync(AmtSession amt, SourceConnection connection, SetMachinePower change, CancellationToken ct)
    {
        if (await amt.ReadIdAsync(ct) is not { } id || AmtSession.KeyOf(id) != change.Device)
            throw new ChangeRefusedException("Another computer answers at this address now.");
        if (await amt.ReadVersionAsync(ct) is not { } version || !int.TryParse(version.Split('.')[0], out var major) || major < Oldest)
            throw new ChangeRefusedException($"Nexus only does this with Intel AMT {Oldest} or newer.");
        var power = await amt.ReadPowerAsync(ct);
        var now = power switch { { IsOn: true } => "On", { IsOn: false } => "Off", { IsAsleep: true } => "Asleep", _ => throw new ChangeRefusedException($"Nexus doesn't know what its state {power.Now} means.") };
        if (change.To == MachinePower.Reset && now != "On")
            throw new ChangeRefusedException("It isn't on. Turn it on instead.");
        var plan = new ChangePlan([new("Power", now, change.To switch { MachinePower.On => "On", MachinePower.Off => "Off", _ => "Off and on" })], null, []);
        if (!plan.IsDone && power.Can.Count > 0 && !power.Can.Contains(Number(change.To)))
            throw new ChangeRefusedException("AMT says that this isn't possible now.");
        if (change.To != MachinePower.On)
            plan.Notes.Add("The power goes at once, as when somebody holds the button. Nothing is saved, and virtual machines on it are not shut down first. When its system still answers, shut it down there.");
        if (!PinnedHttp.IsEncrypted(connection.Address))
            plan.Notes.Add("This goes over the network without encryption.");
        return plan;
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        var change = (SetMachinePower)request;
        using var amt = new AmtSession(connection);
        try
        {
            if (!(await PlanAsync(amt, connection, change, ct)).IsSameAs(plan.Values))
                throw new ChangeRefusedException("It is no longer as the preview showed.");
        }
        catch (SourceException e) when (e is not ChangeRefusedException)
        {
            throw new ChangeRefusedException(e.Message, e); // so far it was only read
        }

        XNamespace service = Service, addressing = AmtSession.Addressing, wsman = AmtSession.Wsman;
        XElement Selector(string name, string value) => new(wsman + "Selector", new XAttribute("Name", name), value);
        var body = new XElement(service + "RequestPowerStateChange_INPUT", new XElement(service + "PowerState", Number(change.To)),
            new XElement(service + "ManagedElement", new XElement(addressing + "Address", addressing.NamespaceName),
                new XElement(addressing + "ReferenceParameters", new XElement(wsman + "ResourceURI", Computer), new XElement(wsman + "SelectorSet", Selector("CreationClassName", "CIM_ComputerSystem"), Selector("Name", "ManagedSystem")))));
        XElement answer;
        try
        {
            answer = await amt.SendAsync(Service + "/RequestPowerStateChange", Service, body, ct);
        }
        catch (HttpStatusException e) when (e.Status is HttpStatusCode.Forbidden or HttpStatusCode.BadRequest)
        {
            throw new ChangeRefusedException("AMT refused it. Does the user of Nexus have the right to remote control?", e);
        }
        return answer.Text("ReturnValue") switch
        {
            "0" or "4096" => new DoneAction(), // 4096: it started on it
            "1" or "5" or "6" or "4097" or "4098" or "4099" => throw new ChangeRefusedException($"AMT refused it ({answer.Text("ReturnValue")})."),
            var other => throw new SourceException($"AMT answered {other ?? "nothing"}, which doesn't say whether it did it."),
        };
    }

    private static int Number(MachinePower to) => to switch { MachinePower.On => AmtPower.On, MachinePower.Off => AmtPower.Off, _ => AmtPower.Reset };
}
