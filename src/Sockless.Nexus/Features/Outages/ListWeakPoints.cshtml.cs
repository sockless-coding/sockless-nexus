using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Outages;

/// <summary>The devices that others need, the ones that take the most with them first.</summary>
[Authorize(Capabilities.View)]
public sealed class ListWeakPointsModel(OutageReader reader) : PageModel
{
    public List<OutageReader.WeakPoint> Rows { get; private set; } = [];
    public bool KnowsPower { get; private set; }

    /// <summary>In use, without a known place in the network.</summary>
    public int Unplaced { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var read = await reader.ReadAsync(ct);
        (KnowsPower, Unplaced, Rows) = (read.KnowsPower, read.Unplaced, read.WeakPoints(ct));
    }
}
