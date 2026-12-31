using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Ups;

/// <summary>Which machines shut down with a UPS, and where an Admin confirms that.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ShowBatteryRuleModel(NexusDbContext db, SoftwareChanger changer, PasswordCheck passwords, IOptions<NexusOptions> options) : PageModel
{
    public sealed record Row(SoftwareChanger.BatteryMachine Machine, SoftwareJob? Last);

    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    public Device Ups { get; private set; } = null!;
    public BatteryRule? Rule { get; private set; }
    public List<Row> Rows { get; private set; } = [];

    /// <summary>The name of the agent that it listens to.</summary>
    public string Reader { get; private set; } = "";
    public bool IsReadByTheSame { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostTurnOnAsync(string? password, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct) || Rule is null)
            return NotFound();
        try
        {
            await ChangeRules.CheckAccountAsync(db, options.Value, User, ct);
            if (!IsReadByTheSame)
                throw new ChangeRefusedException("Another machine reads this UPS now, or none does. Edit it first.");
        }
        catch (ChangeRefusedException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
        if (!await passwords.IsConfirmedAsync(this, password, $"Turn on for {Ups.Name}", isDanger: true))
            return Page();
        (Rule.ConfirmedAt, Rule.ConfirmedBy) = (DateTimeOffset.UtcNow, User.Identity!.Name);
        return await SaveAsync("battery-rule.turned-on", ct);
    }

    public async Task<IActionResult> OnPostTurnOffAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct) || Rule is null)
            return NotFound();
        (Rule.ConfirmedAt, Rule.ConfirmedBy, Rule.StartedAt) = (null, null, null);
        return await SaveAsync("battery-rule.turned-off", ct);
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct) || Rule is null)
            return NotFound();
        db.BatteryRules.Remove(Rule);
        db.Record(User, "battery-rule.deleted", Ups.Name, Rule.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"Nothing shuts down with {Ups.Name} any more.");
        return Redirect("/ups");
    }

    private async Task<IActionResult> SaveAsync(string action, CancellationToken ct)
    {
        db.Record(User, action, Ups.Name, null, Rule!.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/ups/{DeviceId}/shutdown");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { } device)
            return false;
        Ups = device;
        Rule = await db.BatteryRules.FirstOrDefaultAsync(r => r.DeviceId == DeviceId, ct);
        var reader = await db.ReaderOfUpsAsync(DeviceId, ct);
        if (Rule is null)
            return reader is not null; // not a UPS that Nexus can read
        IsReadByTheSame = Rule.SourceId == reader;
        Reader = await db.Sources.Where(s => s.Id == Rule.SourceId).Select(s => s.Name).FirstOrDefaultAsync(ct) ?? "a machine that is gone";
        var jobs = await db.SoftwareJobs.AsNoTracking().Where(j => j.BatteryRuleId == Rule.Id).ToListAsync(ct);
        Rows = [.. (await changer.ForBatteryAsync(device, ct)).Where(m => Rule.Machines.Contains(m.Source.Id)).Select(m => new Row(m, jobs.Where(j => j.SourceId == m.Source.Id).MaxBy(j => j.AskedAt)))];
        return true;
    }
}
