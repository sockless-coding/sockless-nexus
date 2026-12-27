using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>All ports of a switch at once, for one that has to be entered by hand.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class AddPortsModel(NexusDbContext db) : PageModel
{
    public sealed class PortsInput
    {
        [StringLength(50)] public string? Prefix { get; set; } = "Port";
        [Range(0, 999, ErrorMessage = "Enter a number from 0 to 999.")] public int First { get; set; } = 1;
        [Range(1, 100, ErrorMessage = "Enter a number from 1 to 100.")] public int Count { get; set; } = 8;
        [Range(0, 100, ErrorMessage = "Enter a number from 0 to 100.")] public int WithPoe { get; set; }
        [Range(1, 1_000_000, ErrorMessage = "Enter a number from 1.")] public int? SpeedMbps { get; set; } = 1000;
        [Range(1, 4094, ErrorMessage = "Enter a number from 1 to 4094.")] public int? UntaggedVlan { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    [BindProperty] public PortsInput Input { get; set; } = new();
    public string DeviceName { get; private set; } = "";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) is null ? NotFound() : Page();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } device)
            return NotFound();
        if (!ModelState.IsValid)
            return Page();
        var names = Enumerable.Range(Input.First, Input.Count).Select(n => $"{Input.Prefix} {n}".Trim()).ToList();
        if (names.Find(n => device.Interfaces.Exists(i => i.Name.Equals(n, StringComparison.OrdinalIgnoreCase))) is { } taken)
        {
            ModelState.AddModelError("Input.First", $"There already is a \"{taken}\".");
            return Page();
        }
        var ports = names.Select((name, at) => new NetworkInterface { DeviceId = DeviceId, Name = name, SpeedMbps = Input.SpeedMbps, UntaggedVlan = Input.UntaggedVlan, Poe = at < Input.WithPoe ? Poe.On : null }).ToList();
        db.Interfaces.AddRange(ports);
        db.Record(User, "interface.created", $"{DeviceName}: {names[0]} to {names[^1]}", null, new { Names = names, Input.SpeedMbps, Input.UntaggedVlan, Input.WithPoe });
        await db.SaveChangesAsync(ct);
        return Redirect($"/devices/{DeviceId}");
    }

    private async Task<Device?> LoadAsync(CancellationToken ct)
    {
        var device = await db.Devices.AsNoTracking().Include(d => d.Interfaces).FirstOrDefaultAsync(d => d.Id == DeviceId, ct);
        DeviceName = device?.Name ?? "";
        return device;
    }
}
