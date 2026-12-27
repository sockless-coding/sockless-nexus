using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reconciliation;

/// <summary>Records that match several devices, and devices that look alike. Names and addresses only ever make a suggestion here.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class ReviewModel(NexusDbContext db, Reconciler reconciler) : PageModel
{
    public sealed record WaitingRecord(SourceRecord Record, string Source, string Reason, List<Device> Candidates);
    public sealed record Pair(Device First, Device Second, string Reason);

    public List<WaitingRecord> Waiting { get; private set; } = [];
    public List<Pair> Pairs { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        var records = await db.Records.AsNoTracking().ToListAsync(ct);
        var sources = await db.Sources.AsNoTracking().ToDictionaryAsync(s => s.Id, s => s.Name, ct);
        var byDevice = records.ToLookup(r => r.DeviceId);
        List<Identity> identities = [.. devices.Select(d => Identity.Of(d, byDevice[d.Id]))];
        foreach (var record in records.Where(r => r.DeviceId is null && r.MissingSince is null).OrderBy(r => r.Facts.Name))
            if (Matching.Match(record.Facts, record.SourceId, identities) is Unclear unclear)
                Waiting.Add(new(record, sources[record.SourceId], unclear.Reason, [.. devices.Where(d => unclear.Candidates.Contains(d.Id))]));

        var distinct = (await db.Distinctions.AsNoTracking().ToListAsync(ct)).Select(d => (d.FirstId, d.SecondId)).ToHashSet();
        Pairs = [.. Alike(devices).Where(p => Distinction.Between(p.First.Id, p.Second.Id) is var d && !distinct.Contains((d.FirstId, d.SecondId))).Take(100)];
    }

    /// <summary>Only for pairs where one side lacks a MAC address: when both have one and nothing in common, they were told apart by it.</summary>
    public static List<Pair> Alike(IEnumerable<Device> devices)
    {
        var current = devices.Where(d => d is { Status: DeviceStatus.Active, IsTransient: false }).OrderBy(d => d.Id).ToList();
        var pairs = new Dictionary<(Guid, Guid), Pair>();
        Find(d => d.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip.ToString()).Distinct(), ip => $"the address {ip}");
        Find(d => new[] { d.Entered.Name, d.Discovered.Name }.OfType<string>().Select(n => n.Split('.')[0].ToLowerInvariant()).Distinct(), name => $"the name {name}");
        return [.. pairs.Values];

        void Find(Func<Device, IEnumerable<string>> values, Func<string, string> reason)
        {
            foreach (var same in current.SelectMany(d => values(d).Select(v => (Value: v, Device: d))).GroupBy(x => x.Value).Where(g => g.Count() is > 1 and <= 10))
                foreach (var (a, b) in from a in same from b in same where a.Device.Id.CompareTo(b.Device.Id) < 0 select (a.Device, b.Device))
                    if (!HasMac(a) || !HasMac(b))
                        pairs.TryAdd((a.Id, b.Id), new(a, b, reason(same.Key)));
        }

        static bool HasMac(Device device) => device.Interfaces.Any(i => i.Mac is not null);
    }

    public async Task<IActionResult> OnPostAssignAsync(Guid record, Guid? device, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (await reconciler.AssignAsync(record, device, ct) is not { } assigned)
            return NotFound();
        db.Record(User, "device.record-assigned", assigned.Name, null, new { record, Device = assigned.Id });
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect("/review");
    }

    /// <summary>The device that a person described most stays.</summary>
    public async Task<IActionResult> OnPostMergeAsync(Guid first, Guid second, CancellationToken ct)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        var touched = await db.Devices.AsNoTracking().Where(d => d.Id == first || d.Id == second).ToListAsync(ct);
        var into = touched.OrderByDescending(d => d.IsTouched).ThenBy(d => d.CreatedAt).FirstOrDefault()?.Id;
        if (into is null || await reconciler.MergeAsync(into.Value, into == first ? second : first, ct) is not var (target, gone))
            return NotFound();
        db.Record(User, "device.merged", target.Name, gone.Snapshot(), target.Snapshot());
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return Redirect("/review");
    }

    public async Task<IActionResult> OnPostDistinctAsync(Guid first, Guid second, CancellationToken ct)
    {
        var names = await db.Devices.AsNoTracking().Where(d => d.Id == first || d.Id == second).ToListAsync(ct);
        var distinction = Distinction.Between(first, second);
        if (names.Count != 2)
            return NotFound();
        if (!await db.Distinctions.AnyAsync(d => d.FirstId == distinction.FirstId && d.SecondId == distinction.SecondId, ct))
        {
            db.Distinctions.Add(distinction);
            db.Record(User, "device.told-apart", string.Join(", ", names.Select(d => d.Name)), null, distinction);
            await db.SaveChangesAsync(ct);
        }
        return Redirect("/review");
    }
}
