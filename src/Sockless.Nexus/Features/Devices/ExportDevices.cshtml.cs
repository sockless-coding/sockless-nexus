using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>All devices as a CSV file, in the form that the import reads.</summary>
[Authorize(Capabilities.View)]
public sealed class ExportDevicesModel(NexusDbContext db) : PageModel
{
    public static readonly string[] Columns = ["name", "kind", "manufacturer", "model", "serial", "software", "location", "owner", "purchased", "warranty", "tags", "mac", "addresses", "notes", "status", "phases", "support"];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        var tree = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct));
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        // In a fixed order, with the interface that has addresses first: the import gives them to the first one.
        var rows = devices.OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase).Select(d => (string?[])[
            d.Name, d.Type?.Name ?? d.Kind.ToString(), d.Manufacturer, d.Model, d.SerialNumber, d.Software, tree.Path(d.LocationId), d.Owner,
            d.PurchasedOn?.ToString("yyyy-MM-dd"), d.WarrantyEndsOn?.ToString("yyyy-MM-dd"), string.Join(", ", d.Tags),
            string.Join(" ", d.Interfaces.Where(i => i.Mac is not null).OrderBy(i => i.Addresses.Count == 0).ThenBy(i => i.Name, StringComparer.Ordinal).Select(i => MacAddress.Format(i.Mac!))),
            string.Join(" ", d.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip).Distinct().OrderBy(Network.SortKey)), d.Notes, d.Status.ToString(), d.Phases == Phases.None ? null : d.Phases.ToString(), d.SupportEndsOn?.ToString("yyyy-MM-dd")]);
        // The mark at the start makes Excel read it as UTF-8.
        return File(Encoding.UTF8.GetBytes("\uFEFF" + Csv.Write([Columns, .. rows])), "text/csv", $"devices-{DateTime.UtcNow:yyyy-MM-dd}.csv");
    }
}
