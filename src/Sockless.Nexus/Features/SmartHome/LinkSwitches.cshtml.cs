using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.HomeAssistant;

namespace Sockless.Nexus.Features.SmartHome;

/// <summary>Which lights and plugs may be switched from Nexus. Those that it recognises can be allowed together.</summary>
[Authorize(Capabilities.ManageSources)]
public sealed class LinkSwitchesModel(NexusDbContext db, SwitchChoices choices) : PageModel
{
    /// <param name="Item">Null for one that Home Assistant doesn't list any more.</param>
    public sealed record Row(string Entity, HomeSwitch? Item, SwitchLink? Link, Device? Device, SwitchChoices.Match? Match);
    public sealed record Group(Source Source, List<Row> Rows, string? Problem);

    /// <summary>Ticks everything that was recognised.</summary>
    [BindProperty(SupportsGet = true)] public bool Choose { get; set; }
    public List<Group> Groups { get; private set; } = [];

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    public async Task<IActionResult> OnPostAsync(Guid source, string[] entities, CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Groups.Find(g => g.Source.Id == source) is not { } group)
            return NotFound();
        // Worked out again, so the page only says which ones.
        var rows = group.Rows.Where(r => r is { Link: null, Item: not null, Match: not null } && entities.Contains(r.Entity)).ToList();
        if (rows.Count == 0)
        {
            ModelState.AddModelError("", group.Problem ?? "Choose at least one that Nexus recognised.");
            return Page();
        }
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        var ids = rows.Select(r => r.Match!.Device.Id).ToList();
        var devices = await db.Devices.Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, ct);
        var known = await db.SwitchLinks.Where(l => l.SourceId == source).Select(l => l.Entity).ToListAsync(ct);
        var added = 0;
        foreach (var row in rows.Where(r => !known.Contains(r.Entity)))
            if (devices.GetValueOrDefault(row.Match!.Device.Id) is { } device && SwitchChoices.Fits(device))
            {
                SwitchChoices.SetKind(device, row.Item!);
                var link = new SwitchLink { DeviceId = device.Id, SourceId = source, Entity = row.Entity, HomeDevice = row.Item!.Device, Part = row.Item.Part };
                db.SwitchLinks.Add(link);
                db.Record(User, "switch.allowed", device.Name, null, link.Snapshot());
                added++;
            }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify($"{added} can be switched from Nexus now.");
        return Redirect("/smart-home/switching");
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ToListAsync(ct);
        var records = await db.Records.AsNoTracking().Where(r => r.DeviceId != null && r.MissingSince == null).ToListAsync(ct);
        var links = await db.SwitchLinks.AsNoTracking().ToListAsync(ct);
        foreach (var source in await choices.SourcesAsync(ct))
        {
            var (own, items, problem) = (links.Where(l => l.SourceId == source.Id).ToDictionary(l => l.Entity), new List<HomeSwitch>(), (string?)null);
            try
            {
                items = await choices.ListAsync(source, ct);
            }
            catch (SourceException e)
            {
                problem = e.Message;
            }
            // One whose name went to another device isn't the same any more.
            var rows = items.Select(i => (Item: i, Link: own.GetValueOrDefault(i.Entity) is { } link && link.HomeDevice == i.Device ? link : null))
                .Select(x => new Row(x.Item.Entity, x.Item, x.Link, x.Link is null ? null : devices.Find(d => d.Id == x.Link.DeviceId), x.Link is null ? SwitchChoices.Find(x.Item, source.Id, devices, records) : null)).ToList();
            rows.AddRange(own.Values.Where(l => !rows.Exists(r => r.Link?.Id == l.Id)).Select(l => new Row(l.Entity, null, l, devices.Find(d => d.Id == l.DeviceId), null)));
            Groups.Add(new(source, [.. rows.OrderBy(r => r.Link is null).ThenBy(r => r.Match is null).ThenBy(r => Labels.SortKey(r.Item?.Name ?? r.Entity), StringComparer.CurrentCulture)], problem));
        }
    }
}
