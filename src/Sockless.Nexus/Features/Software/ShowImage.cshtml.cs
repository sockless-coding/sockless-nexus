using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Software;

/// <summary>What can be solved in one image.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ShowImageModel(NexusDbContext db) : PageModel
{
    private const int MaxRows = 300;

    public ImageScanFact Scan { get; private set; } = null!;
    public List<(ImageFindingFact Finding, bool IsExploited)> Rows { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct)
    {
        if (await db.ImageScans.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is not { } scan)
            return NotFound();
        Scan = scan.Facts;
        var exploited = (await db.VulnerabilityFeeds.AsNoTracking().Where(f => f.Name == VulnerabilityFeed.Exploited).Select(f => f.Items).FirstOrDefaultAsync(ct) ?? []).ToHashSet();
        Rows = [.. Scan.Findings.Select(f => (f, exploited.Contains(f.Id))).OrderByDescending(f => f.Item2).ThenByDescending(f => f.f.Severity).ThenByDescending(f => Labels.SortKey(f.f.Id), StringComparer.Ordinal).Take(MaxRows)];
        return Page();
    }

    /// <summary>Null for an id of a kind that Nexus doesn't know.</summary>
    public static string? Link(string id) =>
        id.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-') ? null : id.StartsWith("CVE-", StringComparison.Ordinal) ? $"https://www.cve.org/CVERecord?id={id}" : id.StartsWith("GHSA-", StringComparison.Ordinal) ? $"https://github.com/advisories/{id}" : null;
}
