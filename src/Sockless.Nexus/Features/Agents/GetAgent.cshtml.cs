using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Agents;

/// <summary>One agent. Operators may look; the handlers are for Admins.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class GetAgentModel(NexusDbContext db, NexusVersion nexus) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public AgentState State { get; private set; } = null!;
    public List<CollectionRun> Runs { get; private set; } = [];
    public Device? Device { get; private set; }

    /// <summary>What it could scan, and what it was told to although it isn't in there any more.</summary>
    public IEnumerable<string> Networks => State.Agent.Networks.Union(State.Agent.ScanNetworks).Order(StringComparer.Ordinal);

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostSaveAsync(List<string> networks, int interval, bool autoUpdate, SilenceRule whenSilent, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (!await LoadAsync(ct))
            return NotFound();
        if (networks.Exists(n => !Networks.Contains(n)))
            ModelState.AddModelError("", "The agent is not in one of these networks any more. Look again.");
        if (interval is < 5 or > 1440)
            ModelState.AddModelError("", "Choose from 5 to 1440 minutes.");
        if (!ModelState.IsValid)
            return Page();

        var (agent, source) = (State.Agent, State.Source);
        object Now() => new { agent.ScanNetworks, source.IntervalMinutes, agent.AutoUpdate, WhenSilent = agent.WhenSilent.ToString() };
        var before = Now();
        // What it found there is no longer looked for. Left alone, all of it would count as gone.
        if (agent.ScanNetworks.Except(networks).Any())
            db.Records.RemoveRange((await db.Records.Where(r => r.SourceId == Id).ToListAsync(ct)).Where(r => !r.Facts.IsWhole));
        // It hears about another network with its next report, and brings what is there with the one after that.
        if (networks.Except(agent.ScanNetworks).Any())
            source.SettledAt = DateTimeOffset.UtcNow.AddMinutes(3 * interval);
        (agent.ScanNetworks, source.IntervalMinutes, agent.AutoUpdate, agent.WhenSilent) = ([.. networks.Distinct().Order(StringComparer.Ordinal)], interval, autoUpdate, whenSilent);
        db.Record(User, "agent.updated", source.Name, before, Now());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify("Saved. The agent hears it with its next report.");
        return Redirect($"/agents/{Id}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        db.Sources.Remove(State.Source); // its device stays, with what was last known about it
        db.Record(User, "agent.removed", State.Source.Name, new { State.Source.Name, State.Agent.System }, null);
        await db.SaveChangesAsync(ct);
        this.Notify($"{State.Source.Name} was removed, and its credential doesn't work any more. Uninstall it on the machine too: sockless-nexus-agent uninstall");
        return Redirect("/agents");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Agents.FirstOrDefaultAsync(a => a.SourceId == Id, ct) is not { } agent || await db.Sources.FirstOrDefaultAsync(s => s.Id == Id, ct) is not { } source)
            return false;
        Runs = await db.Runs.AsNoTracking().Where(r => r.SourceId == Id).OrderByDescending(r => r.StartedAt).Take(20).ToListAsync(ct);
        Device = await db.Records.Where(r => r.SourceId == Id && r.Key == "host").Join(db.Devices, r => r.DeviceId, d => (Guid?)d.Id, (r, d) => d).AsNoTracking().FirstOrDefaultAsync(ct);
        State = new(new(agent, source, Device, await db.AgentAbsences.AsNoTracking().Where(a => a.SourceId == Id).ToListAsync(ct)), Runs.FirstOrDefault(), nexus);
        return true;
    }
}
