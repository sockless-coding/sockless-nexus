using System.ComponentModel.DataAnnotations;
using System.Net.Sockets;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reservations;

/// <summary>Asks for a fixed address and a name for a device. Leads to a preview, and changes nothing yet.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed partial class EditReservationModel(NexusDbContext db, DeviceChanger changer) : PageModel
{
    public sealed class ReservationInput
    {
        public Guid Source { get; set; }
        [Required(ErrorMessage = "Choose a MAC address.")] public string Mac { get; set; } = "";
        public string? Ip { get; set; }
        [StringLength(63, ErrorMessage = "At most 63 characters.")] public string? HostName { get; set; }
        [StringLength(200, ErrorMessage = "At most 200 characters.")] public string? Description { get; set; }
    }

    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    [BindProperty] public ReservationInput Input { get; set; } = new();
    public Device Device { get; private set; } = null!;
    public List<Source> Sources { get; private set; } = [];
    public IEnumerable<NetworkInterface> Own => Device.Interfaces.Where(i => i.Mac is not null).DistinctBy(i => i.Mac).OrderByDescending(i => i.Addresses.Exists(IsV4)).ThenBy(i => Labels.SortKey(i.Name), StringComparer.Ordinal);
    public InterfaceAddress? Reserved => Own.SelectMany(i => i.Addresses).FirstOrDefault(a => a.Assignment == Assignment.Reservation && IsV4(a));

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        var address = Reserved ?? Own.SelectMany(i => i.Addresses).FirstOrDefault(IsV4);
        var on = Own.FirstOrDefault(i => address is not null && i.Addresses.Contains(address)) ?? Own.First();
        Input = new() { Source = Sources[0].Id, Mac = MacAddress.Format(on.Mac!), Ip = address?.Ip.ToString(), HostName = NotInNames().Replace((Device.Entered.Name ?? Device.Discovered.Name ?? "").ToLowerInvariant(), "-").Trim('-') };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        if (Network.ParseAddress(Input.Ip) is not { AddressFamily: AddressFamily.InterNetwork } ip)
            ModelState.AddModelError("Input.Ip", "Enter an IPv4 address.");
        else if (ModelState.IsValid)
            return await ProposeAsync(new SetReservation(Input.Mac, ip.ToString(), new(ip.ToString(), Input.HostName.OrNull(), Input.Description.OrNull())), ct);
        return Page();
    }

    public async Task<IActionResult> OnPostRemoveAsync(CancellationToken ct)
    {
        ModelState.Clear();
        if (!await LoadAsync(ct) || Reserved is not { } reserved)
            return NotFound();
        return await ProposeAsync(new SetReservation(MacAddress.Format(Own.First(i => i.Addresses.Contains(reserved)).Mac!), reserved.Ip.ToString(), null), ct);
    }

    private async Task<IActionResult> ProposeAsync(SetReservation request, CancellationToken ct)
    {
        try
        {
            var source = Sources.Find(s => s.Id == Input.Source) ?? Sources[0];
            return Redirect($"/changes/{(await changer.ProposeAsync(User, source.Id, DeviceId, request, null, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { } device)
            return false;
        Device = device;
        Sources = [.. changer.Able(await db.Sources.AsNoTracking().OrderBy(s => s.Name).ToListAsync(ct), new SetReservation("", "", null))];
        return Sources.Count > 0 && Own.Any();
    }

    private static bool IsV4(InterfaceAddress address) => address.Ip.AddressFamily == AddressFamily.InterNetwork;

    [GeneratedRegex("[^a-z0-9]+")]
    private static partial Regex NotInNames();
}
