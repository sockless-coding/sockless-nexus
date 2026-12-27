using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Guests;

/// <summary>Asks for a change to a virtual machine or container. Every button leads to a preview, and changes nothing yet.</summary>
[Authorize(Capabilities.ChangeDevices)]
public sealed class ChangeGuestModel(NexusDbContext db, DeviceChanger changer) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid DeviceId { get; set; }
    public Device Device { get; private set; } = null!;
    public DeviceFact Facts { get; private set; } = null!;
    public string SourceName => _source.Name;
    private Source _source = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public Task<IActionResult> OnPostPowerAsync(bool running, CancellationToken ct) => ProposeAsync(key => new SetGuestPower(key, running), ct);
    public Task<IActionResult> OnPostNameAsync(string? name, CancellationToken ct) => ProposeAsync(key => new SetGuestName(key, name.OrNull() ?? throw new ChangeRefusedException("Enter a name.")), ct);
    public Task<IActionResult> OnPostTagsAsync(string? tags, CancellationToken ct) => ProposeAsync(key => new SetGuestTags(key, [.. (tags ?? "").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries).Distinct()]), ct);

    private async Task<IActionResult> ProposeAsync(Func<string, ChangeRequest> request, CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        try
        {
            return Redirect($"/changes/{(await changer.ProposeAsync(User, _source.Id, DeviceId, request(Facts.Key), null, ct)).Id}");
        }
        catch (SourceException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        var records = await db.Records.AsNoTracking().Where(r => r.DeviceId == DeviceId).ToListAsync(ct);
        if (await db.Devices.AsNoTracking().FirstOrDefaultAsync(d => d.Id == DeviceId, ct) is not { } device
            || changer.Find(await db.Sources.AsNoTracking().ToListAsync(ct), records, DeviceId, key => new SetGuestPower(key, true)) is not { } found)
            return false;
        (Device, _source, Facts) = (device, found.Source, records.First(r => r.SourceId == found.Source.Id && r.Key == found.Key).Facts);
        return true;
    }
}
