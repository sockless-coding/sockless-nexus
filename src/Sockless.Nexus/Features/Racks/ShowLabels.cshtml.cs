using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Net.Codecrete.QrCodeGenerator;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Racks;

/// <summary>Labels to print, for one device or for everything in a rack.</summary>
[Authorize(Capabilities.View)]
public sealed class ShowLabelsModel(NexusDbContext db) : PageModel
{
    private const int Border = 4;
    public sealed record Label(Device Device, string Path, int Size);
    public List<Label> Labels { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid? rack, Guid? device, CancellationToken ct)
    {
        var ids = rack is null ? [device ?? Guid.Empty] : await db.Racks.Where(r => r.Id == rack).SelectMany(r => r.Items).Where(i => i.DeviceId != null).Select(i => i.DeviceId!.Value).ToListAsync(ct);
        foreach (var item in (await db.Devices.AsNoTracking().Where(d => ids.Contains(d.Id)).ToListAsync(ct)).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            var code = QrCode.EncodeText($"{Request.Scheme}://{Request.Host}/devices/{item.Id}", QrCode.Ecc.Medium);
            Labels.Add(new(item, code.ToGraphicsPath(Border), code.Size + 2 * Border));
        }
        return Labels.Count > 0 || rack is not null ? Page() : NotFound();
    }
}
