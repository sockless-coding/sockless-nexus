using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Software;

/// <summary>The software of one machine. Operators may look; the handlers are for Admins, and only ask for a preview.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class GetMachineModel(NexusDbContext db, SoftwareChanger changer, PasswordCheck passwords, IOptions<NexusOptions> options) : PageModel
{
    private const int MaxShown = 200;

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    public Source Source { get; private set; } = null!;

    /// <summary>Null when the agent hasn't told anything yet.</summary>
    public MachineSoftware? Machine { get; private set; }
    public bool HasWorker { get; private set; }
    public List<SoftwareItem> Updates { get; private set; } = [];
    public List<SoftwareItem> Installed { get; private set; } = [];
    public int Total { get; private set; }
    public int Found { get; private set; }

    /// <summary>Those that can be updated from here.</summary>
    public int StoreApps { get; private set; }
    public int Vulnerable { get; private set; }
    public List<SoftwareJob> Jobs { get; private set; } = [];
    public SoftwareJob? Open => Jobs.Find(j => j.IsOpen);
    /// <summary>Null when Nexus has no list for its system, or didn't read it yet.</summary>
    public ReleaseState? Release { get; private set; }

    /// <summary>Why it can't be restarted or shut down from here. Null when it can.</summary>
    public string? NoRestart { get; private set; }
    public bool CanChange => Source.ChangesEnabled && User.Can(Capabilities.ChangeDevices);

    public static string ValueOf(SoftwareItem item) => $"{item.Form}|{item.ItemId}";
    public static string ValueOf(SoftwareItem item, SoftwareOwner owner) => $"{item.Form}|{SoftwareOwner.IdOf(owner.Sid, item.ItemId)}";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public Task<IActionResult> OnPostUpdateAsync(List<string> targets, bool mayRestart, CancellationToken ct) => AskAsync(WorkAction.Update, Parse(targets), false, mayRestart, ct);
    public Task<IActionResult> OnPostUpdateSecurityAsync(bool mayRestart, CancellationToken ct) => AskAsync(WorkAction.UpdateAll, [], true, mayRestart, ct);
    public Task<IActionResult> OnPostUpdateAllAsync(bool mayRestart, CancellationToken ct) => AskAsync(WorkAction.UpdateAll, [], false, mayRestart, ct);
    public async Task<IActionResult> OnPostUpdateStoreAsync(CancellationToken ct) =>
        await AskAsync(WorkAction.Update, await db.Software.Where(i => i.SourceId == Id && i.Form == SoftwareForm.StoreApp && i.IsManaged).Select(i => new WorkTarget(i.ItemId, i.Form)).ToListAsync(ct), false, false, ct);

    public Task<IActionResult> OnPostRemoveAsync(List<string> targets, CancellationToken ct) => AskAsync(WorkAction.Remove, Parse(targets), false, false, ct);
    public Task<IActionResult> OnPostRestartAsync(CancellationToken ct) => AskAsync(WorkAction.Restart, [], false, false, ct);
    public Task<IActionResult> OnPostShutDownAsync(CancellationToken ct) => AskAsync(WorkAction.ShutDown, [], false, false, ct);

    public async Task<IActionResult> OnPostInstallAsync(string? name, CancellationToken ct)
    {
        var isWindows = await db.Machines.AnyAsync(m => m.SourceId == Id && m.System == "windows", ct);
        return await AskAsync(WorkAction.Install, name.OrNull() is { } id ? [new(id, isWindows ? SoftwareForm.Application : SoftwareForm.Package)] : [], false, false, ct);
    }

    public static List<WorkTarget> Parse(List<string> targets) =>
        [.. targets.Select(t => t.Split('|', 2)).Where(p => p.Length == 2 && Enum.TryParse<SoftwareForm>(p[0], out var form) && Enum.IsDefined(form)).Select(p => new WorkTarget(p[1], Enum.Parse<SoftwareForm>(p[0]))).Distinct()];

    private async Task<IActionResult> AskAsync(WorkAction action, List<WorkTarget> targets, bool securityOnly, bool mayRestart, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ChangeDevices))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            return Redirect($"/software/jobs/{(await changer.AskAsync(User, Id, action, targets, securityOnly, mayRestart, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    /// <summary>The step after which Nexus can do harm, so it takes the password, and a second factor unless that is turned off.</summary>
    public async Task<IActionResult> OnPostAllowChangesAsync(string? password, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            await ChangeRules.CheckAccountAsync(db, options.Value, User, ct);
            if (!HasWorker)
                throw new ChangeRefusedException("The agent on this machine can't change software.");
        }
        catch (ChangeRefusedException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
        if (!await passwords.IsConfirmedAsync(this, password, $"Allow changes on {Source.Name}"))
            return Page();
        return await SetAsync("agent.changes-on", true, ct);
    }

    public async Task<IActionResult> OnPostStopChangesAsync(CancellationToken ct) =>
        !User.Can(Capabilities.ManageSources) ? Forbid() : await LoadAsync(ct) ? await SetAsync("agent.changes-off", false, ct) : NotFound();

    private async Task<IActionResult> SetAsync(string action, bool allowed, CancellationToken ct)
    {
        await db.Sources.Where(s => s.Id == Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.ChangesEnabled, allowed), ct);
        db.Record(User, action, Source.Name, new { ChangesEnabled = !allowed }, new { ChangesEnabled = allowed });
        await db.SaveChangesAsync(ct);
        return Redirect($"/software/machines/{Id}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == Id && s.Kind == SourceKind.Agent, ct) is not { } source)
            return false;
        Source = source;
        Machine = await db.Machines.AsNoTracking().FirstOrDefaultAsync(m => m.SourceId == Id, ct);
        HasWorker = await db.Agents.AnyAsync(a => a.SourceId == Id && a.WorkAskedAt != null, ct);
        var items = db.Software.AsNoTracking().Where(i => i.SourceId == Id);
        Updates = await items.Where(i => i.Available != null).OrderByDescending(i => i.IsSecurity).ThenBy(i => i.Name).ToListAsync(ct);
        var installed = items.Where(i => i.Version != null);
        Total = await installed.CountAsync(ct);
        StoreApps = await installed.CountAsync(i => i.Form == SoftwareForm.StoreApp && i.IsManaged, ct);
        if ((Q = Q.OrNull()) is { Length: <= 100 } text && text.ToLower() is var words)
            installed = installed.Where(i => i.Name.ToLower().Contains(words) || i.ItemId.ToLower().Contains(words));
        Found = await installed.CountAsync(ct);
        Installed = await installed.OrderBy(i => i.Name).Take(MaxShown).ToListAsync(ct);
        Vulnerable = await db.Findings.Where(f => f.SourceId == Id && f.Fixed != null).Select(f => f.Cve).Distinct().CountAsync(ct);
        Jobs = await db.SoftwareJobs.AsNoTracking().Where(j => j.SourceId == Id).OrderByDescending(j => j.AskedAt).Take(15).ToListAsync(ct);
        Release = (await db.ReadReleasesAsync(DateTimeOffset.UtcNow, ct)).GetValueOrDefault(Id);
        NoRestart = CanChange ? await changer.WhyNoRestartAsync(Id, ct) : null;
        return true;
    }
}
