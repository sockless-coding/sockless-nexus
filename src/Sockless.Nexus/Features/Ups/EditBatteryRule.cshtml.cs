using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Ups;

/// <summary>Writes down which machines shut down with a UPS. Whatever is saved here is off until someone confirms it on its own page.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class EditBatteryRuleModel(NexusDbContext db, SoftwareChanger changer) : PageModel
{
    public sealed class InputModel
    {
        [Range(BatteryRule.MinMinutes, 120, ErrorMessage = "Choose from 5 to 120 minutes.")] public int? Minutes { get; set; }
        [Range(5, 95, ErrorMessage = "Choose from 5 to 95 percent.")] public int? Charge { get; set; }
        [MinLength(1, ErrorMessage = "Choose at least one machine.")] public List<Guid> Machines { get; set; } = [];
    }

    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    [BindProperty] public InputModel Input { get; set; } = new();
    public Device Ups { get; private set; } = null!;
    public List<SoftwareChanger.BatteryMachine> Machines { get; private set; } = [];
    private Guid _reader;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        Input = await db.BatteryRules.AsNoTracking().FirstOrDefaultAsync(r => r.DeviceId == DeviceId, ct) is { } rule
            ? new() { Minutes = rule.Minutes, Charge = rule.Charge, Machines = rule.Machines }
            : new() { Minutes = 10, Machines = [.. Machines.Where(m => m is { IsBehind: true, Why: null }).Select(m => m.Source.Id)] };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        if (Input.Machines.Exists(m => !Machines.Exists(s => s.Source.Id == m)))
            ModelState.AddModelError("Input.Machines", "One of these machines is gone. Look again.");
        if (!ModelState.IsValid)
            return Page();
        var rule = await db.BatteryRules.FirstOrDefaultAsync(r => r.DeviceId == DeviceId, ct);
        var before = rule?.Snapshot();
        if (rule is null)
            db.BatteryRules.Add(rule = new() { DeviceId = DeviceId });
        (rule.SourceId, rule.Minutes, rule.Charge, rule.Machines) = (_reader, Input.Minutes, Input.Charge, [.. Input.Machines.Distinct()]);
        (rule.ConfirmedAt, rule.ConfirmedBy, rule.StartedAt) = (null, null, null); // what was confirmed was another rule
        db.Record(User, before is null ? "battery-rule.added" : "battery-rule.updated", Ups.Name, before, rule.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/ups/{DeviceId}/shutdown");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == DeviceId && d.Status != DeviceStatus.Retired, ct) is not { } device || await db.ReaderOfUpsAsync(DeviceId, ct) is not { } reader)
            return false;
        (Ups, _reader, Machines) = (device, reader, await changer.ForBatteryAsync(device, ct));
        return true;
    }
}
