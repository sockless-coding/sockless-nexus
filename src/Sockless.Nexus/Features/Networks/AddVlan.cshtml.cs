using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Networks;

/// <summary>
/// The list of single changes that bring a new VLAN from the firewall to a port. Several devices can't change as one, so a person
/// goes through it. Nothing is stored: every step is worked out from what was last collected or entered, so it can't be wrong
/// about what is done.
/// </summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class AddVlanModel(NexusDbContext db, DeviceChanger changer, TopologyReader topology) : PageModel
{
    public enum StepState { Done, ToDo, Unknown }

    /// <param name="How">What a person has to do. Null when it is done.</param>
    /// <param name="Url">Where Nexus or the inventory can be changed for it.</param>
    /// <param name="AddTo">The device that Nexus can add the VLAN to itself.</param>
    public sealed record Step(string Title, StepState State, string? How = null, string? Url = null, Guid? AddTo = null);

    [BindProperty(SupportsGet = true)] public int? Vlan { get; set; }
    [BindProperty(SupportsGet = true)] public string? Name { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Firewall { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Port { get; set; }
    public List<Device> Firewalls { get; private set; } = [];
    public List<(Device Switch, List<NetworkInterface> Ports)> Switches { get; private set; } = [];
    public List<Step>? Steps { get; private set; }

    private TopologyReader.Result _all = null!;
    private ProtectedPaths _paths = null!;
    private Dictionary<Guid, Source> _sources = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(Guid device, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Steps?.Exists(s => s.AddTo == device) != true || Find(device) is not { } found)
            return Page();
        try
        {
            return Redirect($"/changes/{(await changer.ProposeAsync(User, found.Source.Id, device, new SetVlan(found.Key, Vlan!.Value, Name), null, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private (Source Source, string Key)? Find(Guid device) => changer.Find(_sources.Values, _all.Records, device, key => new SetVlan(key, 0, ""));

    private async Task LoadAsync(CancellationToken ct)
    {
        _all = await topology.ReadAsync(ct);
        _paths = await topology.ProtectAsync(_all, ct);
        _sources = await db.Sources.AsNoTracking().ToDictionaryAsync(s => s.Id, ct);
        var devices = _all.Devices.Values.Where(d => d.Status != DeviceStatus.Retired).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Firewalls = [.. devices.Where(d => d.Kind == DeviceKind.Router)];
        Switches = [.. devices.Where(d => d.Kind == DeviceKind.Switch).Select(d => (d, d.Interfaces.Where(i => i.Kind == InterfaceKind.Physical).OrderBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal).ToList())).Where(s => s.Item2.Count > 0)];
        Firewall ??= Firewalls.FirstOrDefault()?.Id;
        Name = Name?.Trim();
        if (Vlan is null && Name is null && Port is null)
        {
            ModelState.Clear();
            return; // the empty form
        }

        if (Vlan is not (>= 2 and <= 4000))
            ModelState.AddModelError("Vlan", "Enter a number from 2 to 4000.");
        if (Name is null || !VlanName.IsValid(Name))
            ModelState.AddModelError("Name", VlanName.Rule);
        if (Firewalls.Find(d => d.Id == Firewall) is not { } firewall)
            ModelState.AddModelError("Firewall", "Choose the firewall. It has the kind Router.");
        else if (Switches.Find(s => s.Ports.Exists(p => p.Id == Port)) is not { Switch: { } last, Ports: { } ports })
            ModelState.AddModelError("Port", "Choose a port.");
        else if (ModelState.IsValid)
            Steps = await WorkOutAsync(firewall, last, ports.First(p => p.Id == Port), ct);
    }

    private async Task<List<Step>> WorkOutAsync(Device firewall, Device last, NetworkInterface port, CancellationToken ct)
    {
        List<Step> steps = [];
        var known = await db.Networks.AsNoTracking().FirstOrDefaultAsync(n => n.VlanId == Vlan && n.Prefix != null, ct);
        steps.Add(new($"{firewall.Name}: the VLAN, with an address range", known is null ? StepState.ToDo : StepState.Done, known is not null ? null :
            $"By hand, on the firewall. Add VLAN {Vlan} on the interface that leads to the switches, assign it as a new interface and give it an address, turn on its DHCP server, and add firewall rules: without them, nothing gets through. Nexus sees the new network at the next collection."));

        if (_all.Topology.Path(firewall.Id, last.Id) is not { } path)
        {
            steps.Add(new($"The way from {firewall.Name} to {last.Name}", StepState.Unknown, "Nexus doesn't know how they are connected, so it can't list the ports in between. Enter it on the page of the switch, under Connected to.", $"/devices/{last.Id}/connection"));
            path = [];
        }
        var ends = path.SelectMany(c => (LinkEnd[])[c.Device, c.Uplink]).ToList();
        var switches = ends.Select(e => _all.Devices[e.DeviceId]).Append(last).Where(d => d.Kind == DeviceKind.Switch).DistinctBy(d => d.Id).ToList();
        var controllers = new HashSet<Guid>();
        foreach (var item in switches)
        {
            var found = Find(item.Id);
            // A controller has one list for all its devices.
            if (found is { Source.Kind: SourceKind.UniFi } && !controllers.Add(found.Value.Source.Id))
                continue;
            var vlans = _all.Records.Where(r => r.DeviceId == item.Id && r.MissingSince is null).SelectMany(r => r.Facts.Vlans).ToList();
            var there = vlans.Find(v => v.Id == Vlan);
            steps.Add(there is not null ? new($"{item.Name}: knows VLAN {Vlan}, as {there.Name}", StepState.Done)
                : vlans.Count == 0 ? new($"{item.Name}: knows VLAN {Vlan}", StepState.Unknown, "By hand, on the switch. No source says which VLANs it has, so Nexus can't check this.")
                : new($"{item.Name}: knows VLAN {Vlan}", StepState.ToDo, found is null ? CanBeAllowed(item.Id) ? "By hand, on the switch. Or let Nexus do it: allow changes at its source." : "By hand, on the switch." : null, AddTo: found is null ? null : item.Id));
        }
        foreach (var end in ends.Where(e => _all.Devices[e.DeviceId].Kind == DeviceKind.Switch))
            steps.Add(end.InterfaceId is { } id && _all.Devices[end.DeviceId].Interfaces.Find(i => i.Id == id) is { } link
                ? OnPort(_all.Devices[end.DeviceId], link, "with a tag, towards " + _all.Devices[path.First(c => c.Device == end || c.Uplink == end).OtherEnd(end.DeviceId).DeviceId].Name, link.TaggedVlans.Contains(Vlan!.Value), isTagged: true)
                : new($"{_all.Devices[end.DeviceId].Name}: the port on the way", StepState.Unknown, $"By hand: let VLAN {Vlan} pass with a tag. Nexus doesn't know which port it is.", $"/devices/{end.DeviceId}"));
        steps.Add(OnPort(last, port, "without a tag, for the device on it", port.UntaggedVlan == Vlan));
        return steps;
    }

    /// <summary>Some sources can only be read.</summary>
    private bool CanBeAllowed(Guid device) => _all.Records.Exists(r => r.DeviceId == device && r is { MissingSince: null, Facts.IsWhole: true } && _sources.TryGetValue(r.SourceId, out var source) && changer.For(source.Kind) is not null);

    private Step OnPort(Device device, NetworkInterface port, string how, bool isDone, bool isTagged = false)
    {
        var title = $"{device.Name}, {port.Name}: VLAN {Vlan} {how}";
        if (isDone)
            return new(title, StepState.Done);
        if (port.SourceId is not { } source)
            return new(title, StepState.ToDo, "By hand, on the switch. Then enter it for this port as well.", $"/devices/{device.Id}/interfaces/{port.Id}");
        if (port.UntaggedVlan is null && port.TaggedVlans.Count == 0 && _sources.GetValueOrDefault(source)?.Kind == SourceKind.UniFi)
            return new(title, StepState.Unknown, "UniFi doesn't tell Nexus the VLANs of a port. Look in UniFi. Normally its ports let every VLAN pass with a tag.");
        if (_paths.Ports.ContainsKey(port.Id) || _paths.Gaps.Count > 0)
            return new(title, StepState.ToDo, $"By hand, on the switch. Nexus doesn't touch this port, because {(_paths.Ports.ContainsKey(port.Id) ? "its own way or that of an Admin leads through it" : "it doesn't know well enough which ports must stay as they are")}. {(isTagged ? "Add the VLAN to the others there instead of replacing them" : "Make sure that nothing you need is on it")}, and use a way to undo it, such as commit confirmed.", "/protection");
        return changer.Find([_sources[source]], _all.Records, device.Id, _ => new SetPortVlans(port.Name, null, [])) is null
            ? new(title, StepState.ToDo, changer.For(_sources[source].Kind) is null ? "By hand, on the switch." : "By hand, on the switch. Or let Nexus do it: allow changes at its source.", $"/sources/{source}")
            : new(title, StepState.ToDo, null, $"/devices/{device.Id}/ports/{port.Id}/change");
    }
}
