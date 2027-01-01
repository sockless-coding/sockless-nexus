using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Software;

/// <summary>What a rule does, and where an Admin confirms it.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ShowRuleModel(NexusDbContext db, PasswordCheck passwords, IOptions<NexusOptions> options) : PageModel
{
    public sealed record Row(Source Source, int Updates, SoftwareJob? Last);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public UpdateRule Rule { get; private set; } = null!;
    public List<Row> Rows { get; private set; } = [];

    public static string When(UpdateRule rule) => $"{(rule.Days.Count == 7 ? "Every day" : string.Join(", ", rule.Days))} from {rule.StartsAt:HH:mm} to {rule.StartsAt.AddHours(rule.Hours):HH:mm}";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostTurnOnAsync(string? password, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            await ChangeRules.CheckAccountAsync(db, options.Value, User, ct);
        }
        catch (ChangeRefusedException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
        if (!await passwords.IsConfirmedAsync(this, password, $"Turn on {Rule.Name}"))
            return Page();
        (Rule.ConfirmedAt, Rule.ConfirmedBy) = (DateTimeOffset.UtcNow, User.Identity!.Name);
        return await SaveAsync("update-rule.turned-on", ct);
    }

    public async Task<IActionResult> OnPostTurnOffAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        (Rule.ConfirmedAt, Rule.ConfirmedBy) = (null, null);
        return await SaveAsync("update-rule.turned-off", ct);
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        db.UpdateRules.Remove(Rule);
        db.Record(User, "update-rule.deleted", Rule.Name, Rule.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{Rule.Name} was deleted.");
        return Redirect("/software/rules");
    }

    private async Task<IActionResult> SaveAsync(string action, CancellationToken ct)
    {
        db.Record(User, action, Rule.Name, null, Rule.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/software/rules/{Id}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.UpdateRules.FirstOrDefaultAsync(r => r.Id == Id, ct) is not { } rule)
            return false;
        Rule = rule;
        var sources = await db.Sources.AsNoTracking().Where(s => rule.Machines.Contains(s.Id)).OrderBy(s => s.Name).ToListAsync(ct);
        var updates = await db.Software.Where(i => rule.Machines.Contains(i.SourceId) && i.Available != null && i.IsManaged && i.Form != SoftwareForm.UserApplication && (!rule.SecurityOnly || i.IsSecurity)).GroupBy(i => i.SourceId).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(g => g.Key, g => g.Count, ct);
        var jobs = await db.SoftwareJobs.AsNoTracking().Where(j => j.RuleId == Id).GroupBy(j => j.SourceId).Select(g => g.OrderByDescending(j => j.AskedAt).First()).ToListAsync(ct);
        Rows = [.. sources.Select(s => new Row(s, updates.GetValueOrDefault(s.Id), jobs.Find(j => j.SourceId == s.Id)))];
        return true;
    }
}
