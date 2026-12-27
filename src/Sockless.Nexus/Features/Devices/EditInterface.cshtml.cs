using System.ComponentModel.DataAnnotations;
using System.Net;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

/// <summary>An interface that a person entered, with its addresses. Discovered ones can't be edited: the next collection would undo it.</summary>
[Authorize(Capabilities.EditInventory)]
public sealed class EditInterfaceModel(NexusDbContext db) : PageModel
{
    public sealed class InterfaceInput
    {
        [Required(ErrorMessage = "Enter a name."), StringLength(100)] public string Name { get; set; } = "";
        public InterfaceKind Kind { get; set; }
        [StringLength(30)] public string? Mac { get; set; }
        [Range(1, 1_000_000, ErrorMessage = "Enter a number from 1.")] public int? SpeedMbps { get; set; }
        [StringLength(200)] public string? Description { get; set; }
        [StringLength(4000)] public string? Addresses { get; set; }
        [Range(1, 4094, ErrorMessage = "Enter a number from 1 to 4094.")] public int? UntaggedVlan { get; set; }
        [StringLength(1000)] public string? TaggedVlans { get; set; }
        public Poe? Poe { get; set; }
        public bool? IsEnabled { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty] public InterfaceInput Input { get; set; } = new();
    public string DeviceName { get; private set; } = "";

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } item)
            return NotFound();
        if (Id is not null)
            Input = new()
            {
                Name = item.Name, Kind = item.Kind, Mac = item.Mac is null ? null : MacAddress.Format(item.Mac), SpeedMbps = item.SpeedMbps, Description = item.Description,
                UntaggedVlan = item.UntaggedVlan, TaggedVlans = string.Join(", ", item.TaggedVlans), Poe = item.Poe, IsEnabled = item.IsEnabled,
                Addresses = string.Join('\n', item.Addresses.Where(a => a.SourceId is null).Select(a => a.Ip).OrderBy(Network.SortKey)),
            };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } item)
            return NotFound();

        var mac = MacAddress.Parse(Input.Mac);
        if (Input.Mac.OrNull() is not null && mac is null)
            ModelState.AddModelError("Input.Mac", "Enter 12 hexadecimal digits, such as 00:00:5e:00:53:01.");
        else if (mac is not null && await db.Interfaces.Where(i => i.Mac == mac && i.Id != item.Id && i.DeviceId != DeviceId).Select(i => i.DeviceId).FirstOrDefaultAsync(ct) is var other && other != default)
            ModelState.AddModelError("Input.Mac", $"{(await db.Devices.AsNoTracking().SingleAsync(d => d.Id == other, ct)).Name} already has this address.");

        List<IPAddress> addresses = [];
        foreach (var line in (Input.Addresses ?? "").Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
            if (Network.ParseAddress(line) is { } ip)
                addresses.Add(ip);
            else
                ModelState.AddModelError("Input.Addresses", $"\"{line}\" is not an IP address.");
        List<int> tagged = [];
        foreach (var part in (Input.TaggedVlans ?? "").Split([',', ' '], StringSplitOptions.RemoveEmptyEntries))
            if (int.TryParse(part, out var vlan) && vlan is >= 1 and <= 4094)
                tagged.Add(vlan);
            else
                ModelState.AddModelError("Input.TaggedVlans", $"\"{part}\" is not a VLAN. Enter numbers from 1 to 4094.");
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : item.Snapshot();
        (item.Name, item.Kind, item.Mac, item.SpeedMbps) = (Input.Name.Trim(), Input.Kind, mac, Input.SpeedMbps);
        (item.Description, item.UntaggedVlan, item.TaggedVlans, item.Poe, item.IsEnabled) = (Input.Description.OrNull(), Input.UntaggedVlan, [.. tagged.Distinct().Order()], Input.Poe, Input.IsEnabled);
        item.Addresses.RemoveAll(a => a.SourceId is null && !addresses.Contains(a.Ip));
        foreach (var ip in addresses.Distinct().Where(ip => !item.Addresses.Any(a => a.Ip.Equals(ip))))
        {
            var address = new InterfaceAddress { InterfaceId = item.Id, Ip = ip, Assignment = Assignment.Static };
            item.Addresses.Add(address);
            if (Id is not null)
                db.Addresses.Add(address);
        }
        if (Id is null)
            db.Interfaces.Add(item);
        db.Record(User, Id is null ? "interface.created" : "interface.updated", $"{DeviceName}: {item.Name}", before, item.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/devices/{DeviceId}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (Id is null || await LoadAsync(ct) is not { } item)
            return NotFound();
        db.Interfaces.Remove(item);
        db.Record(User, "interface.deleted", $"{DeviceName}: {item.Name}", item.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        return Redirect($"/devices/{DeviceId}");
    }

    private async Task<NetworkInterface?> LoadAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { } device)
            return null;
        DeviceName = device.Name;
        return Id is null ? new() { DeviceId = DeviceId }
            : await db.Interfaces.Include(i => i.Addresses).FirstOrDefaultAsync(i => i.Id == Id && i.DeviceId == DeviceId && i.SourceId == null, ct);
    }
}
