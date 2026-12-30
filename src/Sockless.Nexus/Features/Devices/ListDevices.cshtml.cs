using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>Searches in memory. A home lab has thousands of devices at most, and names come from two places.</summary>
[Authorize(Capabilities.View)]
public sealed class ListDevicesModel(NexusDbContext db) : PageModel
{
    private const int Most = 500;

    [BindProperty(SupportsGet = true)] public string? Q { get; set; }
    [BindProperty(SupportsGet = true)] public string? Kind { get; set; }
    [BindProperty(SupportsGet = true)] public DeviceStatus? Status { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Location { get; set; }

    /// <summary>Only virtual machines and containers that are running, or that are shut down.</summary>
    [BindProperty(SupportsGet = true)] public bool? Running { get; set; }

    /// <summary>Only the phones and tablets that make up an address for each network.</summary>
    [BindProperty(SupportsGet = true)] public bool Transient { get; set; }

    public int Transients { get; private set; }

    /// <summary>Listed apart too. There are often more of them than of everything else.</summary>
    public int SmartHome { get; private set; }
    public KindChoices Kinds { get; private set; } = new([]);
    public bool HasMachines { get; private set; }
    public List<Device> Rows { get; private set; } = [];
    public int Total { get; private set; }
    public LocationTree Tree { get; private set; } = new([]);
    public bool IsFiltered => Q.OrNull() is not null || Kind.OrNull() is not null || Status is not null || Location is not null || Running is not null;

    public async Task OnGetAsync(CancellationToken ct)
    {
        Kinds = new(await db.DeviceTypes.AsNoTracking().ToListAsync(ct));
        var kind = Kind.OrNull() is { } text ? Kinds.Read(text) : null;
        if (kind is null)
            Kind = null; // no such kind, as in an old bookmark
        Tree = new(await db.Locations.AsNoTracking().ToListAsync(ct));
        var within = Location is { } id ? Tree.Within(id) : null;
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery()
            .Where(d => Status == null ? d.Status != DeviceStatus.Retired : d.Status == Status).ToListAsync(ct);
        Transients = devices.Count(d => d.IsTransient);
        SmartHome = devices.Count(d => d.IsSmartHome);
        HasMachines = Running is not null || devices.Exists(d => d.IsRunning is not null);
        var found = devices
            .Where(d => d.IsTransient == Transient || Q.OrNull() is not null) // a search looks everywhere
            .Where(d => kind is null ? !d.IsSmartHome || IsFiltered : kind.Fits(d))
            .Where(d => Running is null || (d.IsRunning == Running && (Status is not null || d.Status == DeviceStatus.Active)))
            .Where(d => within is null || (d.LocationId is { } at && within.Contains(at)))
            .Where(d => DeviceSearch.Matches(d, Q))
            .OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).ToList();
        Total = found.Count;
        Rows = [.. found.Take(Most)];
    }
}

public static class DeviceSearch
{
    /// <summary>Every word has to be found somewhere. MAC addresses match in any notation.</summary>
    public static bool Matches(Device device, string? query) =>
        (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
        {
            var mac = MacAddress.Parse(word);
            return ((string?[])[device.Name, device.Manufacturer, device.Model, device.SerialNumber, device.Software, device.Owner, device.Type?.Name, .. device.Tags,
                    .. device.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip.ToString()),
                    .. device.Interfaces.SelectMany(i => (string?[])[i.Mac is null ? null : MacAddress.Format(i.Mac), Manufacturers.Find(i.Mac)])])
                .Any(text => text?.Contains(word, StringComparison.CurrentCultureIgnoreCase) == true)
                || (mac is not null && device.Interfaces.Any(i => mac.Equals(i.Mac)));
        });
}
