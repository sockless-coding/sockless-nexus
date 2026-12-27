using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Ports;

/// <summary>Asks for a change to one port of a switch. Every button leads to a preview, and changes nothing yet.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class ChangePortModel(NexusDbContext db, DeviceChanger changer, TopologyReader topology) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid PortId { get; set; }
    public Device Device { get; private set; } = null!;
    public NetworkInterface Port { get; private set; } = null!;
    public List<VlanFact> Vlans { get; private set; } = [];

    /// <summary>A switch where the settings of a port can be changed. Otherwise only its power.</summary>
    public bool HasSettings { get; private set; }
    public bool HasPower { get; private set; }
    private string _key = "";

    /// <summary>Why only the description can be changed.</summary>
    public string? Blocked { get; private set; }
    private Source _source = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public Task<IActionResult> OnPostDescriptionAsync(string? description, CancellationToken ct) => ProposeAsync(port => new SetPortDescription(port, description.OrNull()), ct);
    public Task<IActionResult> OnPostEnabledAsync(bool enabled, CancellationToken ct) => ProposeAsync(port => new SetPortEnabled(port, enabled), ct);
    public Task<IActionResult> OnPostVlansAsync(int? untagged, int[] tagged, CancellationToken ct) => ProposeAsync(port =>
        untagged is null && tagged.Length == 0 ? throw new ChangeRefusedException("Choose at least one VLAN.") : new SetPortVlans(port, untagged, [.. tagged.Distinct().Order()]), ct);

    public Task<IActionResult> OnPostPowerAsync(CancellationToken ct) => ProposeAsync(port => new PowerCyclePort(_key, port), ct);

    private async Task<IActionResult> ProposeAsync(Func<string, ChangeRequest> request, CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            return Redirect($"/changes/{(await changer.ProposeAsync(User, _source.Id, DeviceId, request(Port.Name), null, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var all = await topology.ReadAsync(ct);
        if (all.Devices.GetValueOrDefault(DeviceId) is not { } device || device.Interfaces.Find(i => i.Id == PortId) is not { SourceId: { } sourceId } port)
            return false;
        var sources = await db.Sources.AsNoTracking().Where(s => s.Id == sourceId).ToListAsync(ct);
        var (settings, power) = (changer.Find(sources, all.Records, DeviceId, _ => new SetPortDescription(port.Name, null)), changer.Find(sources, all.Records, DeviceId, key => new PowerCyclePort(key, port.Name)));
        (HasSettings, HasPower) = (settings is not null, power is not null && port.Poe is Poe.On or Poe.Delivering);
        if (!HasSettings && !HasPower)
            return false;
        (Device, Port, (_source, _key)) = (device, port, (settings ?? power)!.Value);
        Vlans = all.Records.Find(r => r.DeviceId == DeviceId && r.SourceId == sourceId)?.Facts.Vlans ?? [];
        var paths = await topology.ProtectAsync(all, ct);
        Blocked = paths.Ports.TryGetValue(PortId, out var reasons) && (HasSettings || !paths.LeadsOnlyToAccessPoint(PortId)) ? $"This port is protected. {string.Join(". ", reasons)}."
            : paths.Gaps.Count > 0 ? "Nexus doesn't know well enough which ports must stay as they are. " + string.Join(" ", paths.Gaps) : null;
        return true;
    }
}
