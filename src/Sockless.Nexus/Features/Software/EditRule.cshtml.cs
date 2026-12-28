using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>Writes a rule down. Whatever is saved here is off until someone confirms it on its own page.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class EditRuleModel(NexusDbContext db) : PageModel
{
    public sealed class InputModel
    {
        [Required(ErrorMessage = "Give it a name."), StringLength(100)] public string Name { get; set; } = "";
        public bool SecurityOnly { get; set; } = true;
        public TimeOnly StartsAt { get; set; } = new(3, 0);
        [Range(1, 12, ErrorMessage = "Choose from 1 to 12 hours.")] public int Hours { get; set; } = 2;
        [MinLength(1, ErrorMessage = "Choose at least one day.")] public List<DayOfWeek> Days { get; set; } = [];
        public bool MayRestart { get; set; }
        [MinLength(1, ErrorMessage = "Choose at least one machine.")] public List<Guid> Machines { get; set; } = [];
    }

    public static readonly DayOfWeek[] Week = [DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday, DayOfWeek.Saturday, DayOfWeek.Sunday];

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public InputModel Input { get; set; } = new();
    public List<Source> Machines { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Id is null)
        {
            Input.Days = [.. Week];
            return Page();
        }
        if (await db.UpdateRules.AsNoTracking().FirstOrDefaultAsync(r => r.Id == Id, ct) is not { } rule)
            return NotFound();
        Input = new() { Name = rule.Name, SecurityOnly = rule.SecurityOnly, StartsAt = rule.StartsAt, Hours = rule.Hours, Days = rule.Days, MayRestart = rule.MayRestart, Machines = rule.Machines };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Input.Machines.Exists(m => !Machines.Exists(s => s.Id == m)))
            ModelState.AddModelError("Input.Machines", "One of these machines is gone. Look again.");
        if (Input.Days.Exists(d => !Enum.IsDefined(d)))
            ModelState.AddModelError("Input.Days", "Choose from the days of the week.");
        if (!ModelState.IsValid)
            return Page();
        var rule = Id is null ? new() : await db.UpdateRules.FirstOrDefaultAsync(r => r.Id == Id, ct);
        if (rule is null)
            return NotFound();
        var before = Id is null ? null : rule.Snapshot();
        (rule.Name, rule.SecurityOnly, rule.StartsAt, rule.Hours, rule.MayRestart) = (Input.Name.Trim(), Input.SecurityOnly, Input.StartsAt, Input.Hours, Input.MayRestart);
        (rule.Days, rule.Machines) = ([.. Week.Where(Input.Days.Contains)], [.. Input.Machines.Distinct()]);
        (rule.ConfirmedAt, rule.ConfirmedBy) = (null, null); // what was confirmed was another rule
        if (Id is null)
            db.UpdateRules.Add(rule);
        db.Record(User, Id is null ? "update-rule.added" : "update-rule.updated", rule.Name, before, rule.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/software/rules/{rule.Id}");
    }

    private async Task LoadAsync(CancellationToken ct) =>
        Machines = await db.Sources.AsNoTracking().Where(s => db.Machines.Any(m => m.SourceId == s.Id)).OrderBy(s => s.Name).ToListAsync(ct);
}
