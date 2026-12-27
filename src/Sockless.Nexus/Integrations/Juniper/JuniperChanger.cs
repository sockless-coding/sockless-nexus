using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Juniper;

/// <summary>
/// Settings of a port, always with a confirmed commit: unless Nexus confirms it within ten minutes, the switch goes back to the old
/// configuration by itself. Only for the older kind of VLAN configuration ("port-mode").
/// </summary>
public sealed partial class JuniperChanger : IChanger
{
    private const string Base = "urn:ietf:params:xml:ns:netconf:capability:", ConfirmedCommit = Base + "confirmed-commit:1.0", Candidate = Base + "candidate:1.0";
    private const int RollBackSeconds = 600;

    /// <summary>The releases that the fake switch of the tests speaks like. No real one was ever tested.</summary>
    private static readonly string[] Releases = ["12.3", "15.1"];

    public SourceKind Kind => SourceKind.Juniper;
    public string[] Steps =>
    [
        "Keep a console cable at hand, and a saved copy of the configuration.",
        "Make a login class for Nexus: set system login class nexus permissions [ configure view view-configuration interface interface-control ]",
        "Give it to its user: set system login user nexus class nexus",
        $"Changes are only made on Junos {string.Join(" and ", Releases)}, and only when the switch can take them back by itself (confirmed commit).",
        "To add VLANs, the class needs another permission. Juniper's documentation names routing-control for some releases and system-control for others, so try the narrower one first.",
        "Start with the description of a port that nobody uses, then turn that port off and on.",
    ];
    public string Safety => "The switch takes the change back by itself after 10 minutes, unless Nexus can sign in again, reads that it is right, and confirms it.";
    public TimeSpan Settles => TimeSpan.FromSeconds(RollBackSeconds + 90);

    public bool Can(ChangeRequest request) => request is SetPortDescription or SetPortEnabled or SetPortVlans or SetVlan;

    public async Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        using var session = await OpenAsync(connection, ct);
        var software = await session.AskAsync("get-software-information", ct);
        var version = software.Descendants("junos-version").FirstOrDefault()?.Value.Trim() ?? VersionInBrackets().Match(string.Join(' ', software.Descendants("comment").Select(c => c.Value))).Groups[1].Value;
        if (!Releases.Any(r => version.StartsWith(r, StringComparison.Ordinal) && version.Length > r.Length && !char.IsAsciiDigit(version[r.Length])))
            throw new ChangeRefusedException($"Changes were never tested on Junos {version.OrNull() ?? "of an unknown version"}, so Nexus doesn't make any there. Reading still works.");
        return Plan(await ReadAsync(session, ct), request);
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        var session = await OpenAsync(connection, ct);
        var isCommitting = false;
        try
        {
            // Fails when someone else is editing. When this session ends, the lock and everything not committed go with it.
            await session.AskAsync(new XElement("lock", new XElement("target", new XElement("candidate"))), ct);
            var waiting = await session.AskAsync(new XElement("get-configuration", new XAttribute("compare", "rollback"), new XAttribute("rollback", "0"), new XAttribute("format", "text")), ct);
            if (waiting.Descendants("configuration-output").FirstOrDefault() is not { } output || output.Value.OrNull() is not null)
                throw new ChangeRefusedException("Someone has changes on the switch that are not committed yet. Nexus would commit them too.");
            var change = request;
            var config = await ReadAsync(session, ct);
            if (!Plan(config, change).IsSameAs(plan.Values))
                throw new ChangeRefusedException("It is no longer set as the preview showed.");

            await session.AskAsync(new XElement("edit-config", new XElement("target", new XElement("candidate")), new XElement("config", new XElement("configuration", change is SetVlan vlan ? new XElement("vlans", Edit(config, vlan)) : new XElement("interfaces", Edit(config, (PortChange)change))))), ct);
            await session.AskAsync(new XElement("validate", new XElement("source", new XElement("candidate"))), ct);
            isCommitting = true;
            await session.AskAsync(new XElement("commit", new XElement("confirmed"), new XElement("confirm-timeout", RollBackSeconds)), ct);
            return new Pending(session);
        }
        catch (Exception e)
        {
            if (e is JunosException or ChangeRefusedException)
                await DiscardAsync(session);
            session.Dispose();
            // Before the commit nothing takes effect. A refused commit doesn't either.
            throw e is JunosException || (!isCommitting && e is SourceException) ? new ChangeRefusedException(e.Message, e) : e;
        }
    }

    private static async Task DiscardAsync(JunosSession session)
    {
        try
        {
            await session.AskAsync("discard-changes", CancellationToken.None);
        }
        catch (SourceException)
        {
            // Ending the session does the same.
        }
    }

    private static async Task<JunosSession> OpenAsync(SourceConnection connection, CancellationToken ct)
    {
        JunosSession session;
        try
        {
            session = await JunosSession.OpenAsync(connection, ct, patience: 180);
        }
        catch (SourceException e) when (e is not UntrustedSourceException)
        {
            throw new ChangeRefusedException(e.Message, e);
        }
        if (session.Capabilities.Contains(ConfirmedCommit) && session.Capabilities.Contains(Candidate))
            return session;
        session.Dispose();
        throw new ChangeRefusedException("This switch doesn't offer to take a change back by itself (confirmed commit), so Nexus doesn't change it.");
    }

    /// <summary>What is configured and committed, not what is being edited.</summary>
    private static async Task<XElement> ReadAsync(JunosSession session, CancellationToken ct) =>
        (await session.AskAsync(new XElement("get-config", new XElement("source", new XElement("running")),
            new XElement("filter", new XAttribute("type", "subtree"), new XElement("configuration", new XElement("interfaces"), new XElement("vlans")))), ct)).Descendants("configuration").FirstOrDefault()
        ?? throw new ChangeRefusedException("The switch doesn't show its configuration to the user of Nexus.");

    private static ChangePlan Plan(XElement config, ChangeRequest change) => change switch
    {
        PortChange port => Plan(config, port),
        SetVlan vlan => Plan(config, vlan),
        _ => throw new System.Diagnostics.UnreachableException(),
    };

    private static ChangePlan Plan(XElement config, SetVlan change)
    {
        if (change.Id is < 1 or > 4094 || (change.Name is { } text && !VlanName.IsValid(text)))
            throw new ChangeRefusedException($"A VLAN has a number from 1 to 4094. {VlanName.Rule}");
        var vlans = config.Element("vlans")?.Elements("vlan").ToList() ?? [];
        if (config.Element("vlans")?.DescendantsAndSelf().Any(e => e.Attribute("inactive") is not null) == true || vlans.Exists(v => v.Element("vlan-range") is not null))
            throw new ChangeRefusedException("The list of VLANs has deactivated parts or ranges, which Nexus doesn't understand. Do it on the switch.");
        var now = Vlan(config, change.Id)?.Element("name")!.Value.Trim();
        if (now is not null && change.Name is not null && now != change.Name)
            throw new ChangeRefusedException($"The switch has a VLAN {change.Id} already. It is called {now}.");
        if (now is null && change.Name is not null && vlans.Exists(v => v.Element("name")?.Value.Trim() == change.Name))
            throw new ChangeRefusedException($"The switch has a VLAN called {change.Name} already, with another number.");
        if (now is not null && change.Name is null
            && (Vlan(config, change.Id)!.Elements().Any(e => e.Name.LocalName is not ("name" or "vlan-id")) || config.Element("interfaces")?.Descendants().Any(e => e.Name.LocalName is "members" or "native-vlan-id" && (e.Value.Trim() == now || e.Value.Trim() == $"{change.Id}")) == true))
            throw new ChangeRefusedException($"{now} is still used on the switch, or has more settings.");
        return new([new($"VLAN {change.Id}", now, change.Name)], change with { Name = now }, []);
    }

    private static XElement Edit(XElement config, SetVlan change) => change.Name is null
        ? new("vlan", new XAttribute("operation", "delete"), new XElement("name", Vlan(config, change.Id)!.Element("name")!.Value))
        : new("vlan", new XElement("name", change.Name), new XElement("vlan-id", change.Id));

    private static XElement? Vlan(XElement config, int id) => config.Element("vlans")?.Elements("vlan").FirstOrDefault(v => v.Element("vlan-id")?.Value.Trim() == $"{id}" && v.Element("name") is not null);

    private static ChangePlan Plan(XElement config, PortChange change)
    {
        if (!PortName().IsMatch(change.Port))
            throw new ChangeRefusedException("This is not a port that Nexus can change.");
        var port = Port(config, change.Port);
        // A deactivated statement looks like one that works.
        if (port?.DescendantsAndSelf().Any(e => e.Attribute("inactive") is not null) == true || config.Element("interfaces")?.Attribute("inactive") is not null)
            throw NotUnderstood("parts of its settings are deactivated");
        switch (change)
        {
            case SetPortDescription description:
                if (description.Description is { } text && (text.Length > 200 || text.Trim() != text || text == "" || text.Any(char.IsControl)))
                    throw new ChangeRefusedException("The description may have 200 characters on one line.");
                var old = port?.Element("description")?.Value.OrNull();
                return new([new("Description", old, description.Description)], description with { Description = old }, []);
            case SetPortEnabled enabled:
                CheckShared(config, port, change.Port);
                var isOn = port?.Element("disable") is null;
                return new([new("Port", isOn ? "On" : "Off", enabled.Enabled ? "On" : "Off")], enabled with { Enabled = isOn }, []);
            case SetPortVlans vlans:
                CheckShared(config, port, change.Port);
                var (untagged, tagged) = Vlans(config, port, change.Port);
                var names = Names(config);
                if (vlans.Tagged.Distinct().Count() != vlans.Tagged.Length || (vlans.Untagged is { } main && vlans.Tagged.Contains(main)))
                    throw new ChangeRefusedException("A VLAN can only be on the port once, tagged or not.");
                foreach (var id in vlans.Tagged.Append(vlans.Untagged ?? 0).Where(id => id != 0 && !names.ContainsKey(id)))
                    throw new ChangeRefusedException($"The switch has no VLAN {id}.");
                return new([new("Untagged VLAN", Name(untagged), Name(vlans.Untagged)), new("Tagged VLANs", List(tagged), List(vlans.Tagged))], vlans with { Untagged = untagged, Tagged = tagged }, []);

                string? Name(int? id) => id is null ? null : names.TryGetValue(id.Value, out var name) ? $"{id} {name}" : $"{id}";
                string? List(int[] ids) => string.Join(", ", ids.Order().Select(id => Name(id))).OrNull();
            default:
                throw new System.Diagnostics.UnreachableException();
        }
    }

    private static XElement Edit(XElement config, PortChange change)
    {
        var port = Port(config, change.Port);
        var edit = new XElement("interface", new XElement("name", change.Port));
        switch (change)
        {
            case SetPortDescription { Description: { } text }:
                edit.Add(new XElement("description", text));
                break;
            case SetPortDescription:
                edit.Add(Delete("description"));
                break;
            case SetPortEnabled { Enabled: var enabled }:
                edit.Add(enabled ? Delete("disable") : new XElement("disable"));
                break;
            case SetPortVlans vlans:
                var names = Names(config);
                var switching = Switching(port);
                var parts = new XElement("ethernet-switching");
                var isTrunk = vlans.Tagged.Length > 0;
                int[] members = isTrunk ? vlans.Tagged : vlans.Untagged is { } only ? [only] : [];
                Set("port-mode", isTrunk ? new("port-mode", "trunk") : members.Length > 0 ? new("port-mode", "access") : null);
                Set("vlan", members.Length == 0 ? null : new("vlan", switching?.Element("vlan") is null ? null : new XAttribute("operation", "replace"), members.Select(id => new XElement("members", names[id]))));
                Set("native-vlan-id", isTrunk && vlans.Untagged is { } native ? new("native-vlan-id", native) : null);

                void Set(string name, XElement? value)
                {
                    if (value is not null)
                        parts.Add(value);
                    else if (switching?.Element(name) is not null)
                        parts.Add(Delete(name));
                }
                edit.Add(new XElement("unit", new XElement("name", 0), new XElement("family", parts)));
                break;
        }
        return edit;

        static XElement Delete(string name) => new(name, new XAttribute("operation", "delete"));
    }

    private static XElement? Port(XElement config, string name) => config.Element("interfaces")?.Elements("interface").FirstOrDefault(i => i.Element("name")?.Value.Trim() == name);
    private static XElement? Switching(XElement? port) => port?.Elements("unit").FirstOrDefault(u => u.Element("name")?.Value.Trim() == "0")?.Element("family")?.Element("ethernet-switching");

    private static Dictionary<int, string> Names(XElement config) =>
        (from vlan in config.Element("vlans")?.Elements("vlan") ?? []
         let name = vlan.Element("name")?.Value.OrNull()
         where name is not null && int.TryParse(vlan.Element("vlan-id")?.Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out _)
         select (Id: int.Parse(vlan.Element("vlan-id")!.Value.Trim(), CultureInfo.InvariantCulture), name)).DistinctBy(v => v.Id).ToDictionary();

    /// <summary>A port can also get its settings from elsewhere. Then changing the port alone has another effect than the preview says.</summary>
    private static void CheckShared(XElement config, XElement? port, string name)
    {
        var interfaces = config.Element("interfaces");
        if (interfaces?.Element("apply-groups") is not null || port?.Descendants("apply-groups").Any() == true || interfaces?.Elements("interface-range").Any(r => IsIn(r, name)) == true)
            throw NotUnderstood("it gets settings from a group or a range of ports");
        if (port?.Descendants().Any(e => e.Name.LocalName is "ieee-802.3ad" or "802.3ad") == true)
            throw NotUnderstood("it is part of a bundle");
    }

    private static bool IsIn(XElement range, string port) =>
        range.Elements("member").Select(m => m.Element("name")?.Value ?? m.Value).Any(m => Regex.IsMatch(port, "^" + Regex.Escape(m.Trim()).Replace(@"\*", ".*").Replace(@"\[", "[").Replace("]", "]") + "$"))
        || range.Elements("member-range").Any(m => Compare(m.Element("name")?.Value, port) <= 0 && Compare(port, m.Element("end-range")?.Value) <= 0);

    private static int Compare(string? a, string? b) => string.CompareOrdinal(Labels.SortKey(a?.Trim() ?? ""), Labels.SortKey(b?.Trim() ?? ""));

    private static (int? Untagged, int[] Tagged) Vlans(XElement config, XElement? port, string name)
    {
        var units = port?.Elements("unit").ToList() ?? [];
        var families = units.SelectMany(u => u.Element("family")?.Elements() ?? []).ToList();
        if (units.Count > 1 || families.Exists(f => f.Name.LocalName != "ethernet-switching"))
            throw NotUnderstood("it is not only a switch port");
        if (port?.Descendants("interface-mode").Any() == true || port?.Element("native-vlan-id") is not null)
            throw NotUnderstood("the switch has the newer kind of VLAN configuration");
        if (config.Element("vlans")?.Elements("vlan").Any(v => v.Elements("interface").Any(i => (i.Element("name")?.Value ?? i.Value).Trim().Split('.')[0] == name)) == true)
            throw NotUnderstood("its VLAN is set in the list of VLANs instead of on the port");

        var ids = Names(config).ToDictionary(n => n.Value, n => n.Key, StringComparer.Ordinal);
        var switching = Switching(port);
        var members = switching?.Element("vlan")?.Elements("members").Select(m => Id(m.Value)).ToArray() ?? [];
        var native = switching?.Element("native-vlan-id") is { } own ? Id(own.Value) : (int?)null;
        return (switching?.Element("port-mode")?.Value.Trim(), members) switch
        {
            (null or "access", []) when native is null => (null, []),
            (null or "access", [var only]) when native is null => (only, []),
            ("trunk", _) => (native, [.. members.Order()]),
            _ => throw NotUnderstood("its VLANs are set in an unusual way"),
        };

        int Id(string text) => ids.TryGetValue(text.Trim(), out var id) || int.TryParse(text.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out id) ? id : throw NotUnderstood($"it has \"{text.Trim()}\" as VLAN");
    }

    private static ChangeRefusedException NotUnderstood(string why) => new($"Nexus can't change this port, because {why}. Do it on the switch.");

    /// <summary>The session stays open and holds the lock until the change is confirmed.</summary>
    private sealed class Pending(JunosSession session) : IAppliedChange
    {
        public async Task KeepAsync(CancellationToken ct)
        {
            await session.AskAsync("commit", ct);
            try
            {
                await session.AskAsync(new XElement("unlock", new XElement("target", new XElement("candidate"))), ct);
            }
            catch (SourceException)
            {
                // The change is confirmed. The lock goes with the session.
            }
        }

        public async Task UndoAsync(CancellationToken ct)
        {
            await session.AskAsync(new XElement("load-configuration", new XAttribute("rollback", "1")), ct);
            await session.AskAsync("commit", ct);
        }

        public ValueTask DisposeAsync()
        {
            session.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    [GeneratedRegex(@"^(ge|xe|et|fe)-\d+/\d+/\d+$")]
    private static partial Regex PortName();

    [GeneratedRegex(@"\[([^\]]+)\]")]
    private static partial Regex VersionInBrackets();
}
