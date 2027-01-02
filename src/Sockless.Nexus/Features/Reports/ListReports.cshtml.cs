using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Reports;

[Authorize(Capabilities.ReadReports)]
public sealed class ListReportsModel(NexusDbContext db) : PageModel
{
    private const int PageSize = 50;

    public List<Report> Reports { get; private set; } = [];
    public DateTimeOffset? Older { get; private set; }

    public async Task OnGetAsync(DateTimeOffset? before, CancellationToken ct)
    {
        var until = before?.ToUniversalTime();
        // Without what is in them.
        Reports = await db.Reports.AsNoTracking().Where(r => until == null || r.MadeAt < until).OrderByDescending(r => r.MadeAt).Take(PageSize + 1)
            .Select(r => new Report { Id = r.Id, Kind = r.Kind, From = r.From, To = r.To, MadeAt = r.MadeAt, By = r.By }).ToListAsync(ct);
        if (Reports.Count > PageSize)
        {
            Reports.RemoveAt(PageSize);
            Older = Reports[^1].MadeAt;
        }
    }
}
