using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>Updates that wait on devices without an agent. Nexus only shows them: they are installed on the device itself.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListDeviceUpdatesModel(NexusDbContext db) : PageModel
{
    public List<UpdateReader.Entry> Rows { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct) =>
        Rows = [.. (await db.ReadUpdatesAsync(DateTimeOffset.UtcNow, ct)).OrderBy(r => r.Facts.IsKnown ? r.Facts.Waiting.Count > 0 ? 0 : 2 : 1).ThenBy(r => Labels.SortKey(r.Device.Name), StringComparer.Ordinal)];
}
