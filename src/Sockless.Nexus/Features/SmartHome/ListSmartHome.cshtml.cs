using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.SmartHome;

public enum SmartHomeView { Devices, Unsorted }

/// <summary>How it talks to the rest. Network when nobody says whether that is over a cable or not.</summary>
public enum SmartConnection { Zigbee, Thread, WiFi, Network, NotKnown }

/// <summary>
/// Everything in a smart home, whatever it is connected with, and the devices that nobody said the kind of. One of the two at a time.
/// Several can get a kind at once. Everyone may look; saying what something is needs more.
/// </summary>
[Authorize(Capabilities.View)]
public sealed class ListSmartHomeModel(NexusDbContext db) : PageModel
{
    public const int Most = 500;

    public sealed record Row(Device Device, SmartConnection Connection, ZigbeeFact? Zigbee, ThreadFact? Thread)
    {
        public bool NeedsAttention => Device.Status == DeviceStatus.Missing || Zigbee is { IsOffline: true } || Zigbee?.NeedsBattery() == true || Thread is { IsOnline: false };
    }

    [BindProperty(SupportsGet = true)] public SmartHomeView View { get; set; }
    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public SmartConnection? Connection { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Location { get; set; }

    public List<Row> Rows { get; private set; } = [];

    /// <summary>With the filters, also those that don't fit on the page.</summary>
    public int Found { get; private set; }
    /// <summary>What this person can turn on and off.</summary>
    public ILookup<Guid, SwitchLink> Switches { get; private set; } = Array.Empty<SwitchLink>().ToLookup(l => l.DeviceId);
    public int Total { get; private set; }
    public int Unsorted { get; private set; }
    public KindChoices Kinds { get; private set; } = new([]);
    public LocationTree Tree { get; private set; } = new([]);
    public bool CanEdit => User.Can(Capabilities.EditInventory);

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    /// <summary>Gives the chosen devices a kind. An empty one means: what the sources say.</summary>
    public async Task<IActionResult> OnPostAsync(Guid[] devices, string? to, CancellationToken ct)
    {
        if (!CanEdit)
            return Forbid();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        var kinds = new KindChoices(await db.DeviceTypes.ToListAsync(ct));
        var choice = to.OrNull() switch { null => null, "discovered" => new(null, null), var text => kinds.Read(text) };
        if (choice is null)
            ModelState.AddModelError("", "Choose what the devices are.");
        if (devices.Length == 0)
            ModelState.AddModelError("", "Choose at least one device.");
        if (!ModelState.IsValid || choice is null)
        {
            await LoadAsync(ct);
            return Page();
        }

        // Only what this page lists. A switch or router that became a lamp would drop out of the protected paths.
        var chosen = (await db.Devices.Where(d => devices.Contains(d.Id) && d.Status != DeviceStatus.Retired).ToListAsync(ct)).Where(d => d.IsSmartHome || IsUnsorted(d)).ToList();
        foreach (var device in chosen)
        {
            var before = device.Snapshot();
            device.Choose(choice.Kind, choice.Type);
            device.NewSince = null; // whoever says what it is knows it
            db.Record(User, "device.updated", device.Name, before, device.Snapshot());
        }
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify($"{chosen.Count} {(chosen.Count == 1 ? "device was" : "devices were")} saved.");
        return Redirect(View == SmartHomeView.Unsorted ? "/smart-home?view=Unsorted" : "/smart-home");
    }

    /// <summary>Phones that make up an address are left out: the next time they are another device.</summary>
    private static bool IsUnsorted(Device device) => device is { Kind: DeviceKind.Other, TypeId: null, IsTransient: false };

    private async Task LoadAsync(CancellationToken ct)
    {
        Kinds = new(await db.DeviceTypes.AsNoTracking().ToListAsync(ct));
        if (User.Can(Capabilities.SwitchDevices))
            Switches = (await db.SwitchLinks.AsNoTracking().Where(l => db.Sources.Any(s => s.Id == l.SourceId && s.Enabled && s.ChangesEnabled)).ToListAsync(ct)).OrderBy(l => l.Part).ToLookup(l => l.DeviceId);
        Tree = new(await db.Locations.AsNoTracking().ToListAsync(ct));
        var all = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().Where(d => d.Status != DeviceStatus.Retired).ToListAsync(ct);
        (Total, Unsorted) = (all.Count(d => d.IsSmartHome), all.Count(IsUnsorted));
        if (!Enum.IsDefined(View))
            View = SmartHomeView.Devices;

        var listed = all.Where(d => View == SmartHomeView.Unsorted ? IsUnsorted(d) : d.IsSmartHome).ToList();
        var ids = listed.Select(d => d.Id).ToList();
        var records = (await db.Records.AsNoTracking().Where(r => r.DeviceId != null && ids.Contains(r.DeviceId.Value) && r.MissingSince == null).ToListAsync(ct)).ToLookup(r => r.DeviceId!.Value, r => r.Facts);

        var kind = View == SmartHomeView.Devices && Kind.OrNull() is { } text ? Kinds.Read(text) : null;
        var within = Location is { } id ? Tree.Within(id) : null;
        var found = listed.Where(d => kind is null || kind.Fits(d)).Where(d => within is null || (d.LocationId is { } at && within.Contains(at))).Where(d => Devices.DeviceSearch.Matches(d, Q))
            .Select(d => RowOf(d, [.. records[d.Id]])).Where(r => Connection is null || r.Connection == Connection)
            .OrderBy(r => !r.NeedsAttention).ThenBy(r => Labels.SortKey(r.Device.Name), StringComparer.CurrentCulture).ToList();
        (Found, Rows) = (found.Count, [.. found.Take(Most)]);
    }

    private static Row RowOf(Device device, List<DeviceFact> facts)
    {
        var (zigbee, thread) = (facts.Select(f => f.Zigbee).FirstOrDefault(z => z is not null), facts.Select(f => f.Thread).FirstOrDefault(t => t is not null));
        return new(device, zigbee is not null ? SmartConnection.Zigbee
            : thread is not null ? SmartConnection.Thread
            : facts.Exists(f => f.IsWireless) ? SmartConnection.WiFi
            : device.Interfaces.Count > 0 ? SmartConnection.Network
            : SmartConnection.NotKnown, zigbee, thread);
    }
}
