using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Exposures;

/// <summary>The ways to look at what is published. One at a time.</summary>
public enum ExposureView { Map, Table, Hosts }

/// <summary>What is published, who gets in, and what answers. What can be reached from the internet comes first.</summary>
[Authorize(Capabilities.View)]
public sealed class ListExposuresModel(NexusDbContext db, ExposureReader reader) : PageModel
{
    public sealed record Group(string Title, List<ExposureReader.Entry> Entries);

    [BindProperty(SupportsGet = true)] public ExposureView View { get; set; }

    /// <summary>Null when there is nothing to draw, or another view is shown.</summary>
    public ExposureMap? Map { get; private set; }
    public List<Group> Groups { get; private set; } = [];
    public List<ContainerHost> Hosts { get; private set; } = [];
    public Domain.Exposures Exposures { get; private set; } = null!;

    /// <summary>Sources whose last run failed, or never was: what is shown of them is old.</summary>
    public List<Source> Late { get; private set; } = [];
    public bool HasGate { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        var devices = await db.Devices.AsNoTracking().Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);
        var read = await reader.ReadAsync(devices, ct);
        (Hosts, Exposures) = (read.Hosts, read.Exposures);
        var sources = await db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.Gate || s.Kind == SourceKind.Port).OrderBy(s => s.Name).ToListAsync(ct);
        HasGate = sources.Exists(s => s.Kind == SourceKind.Gate);
        Late = [.. sources.Where(s => !s.Enabled || s.Failures > 0 || s.IsUntrusted)];

        List<ExposureReader.Entry> Entries(Func<SiteFact, bool> which) => [.. read.Sites.Where(s => which(s.Facts)).SelectMany(read.Entries)];
        Groups = [.. new Group[]
        {
            new("Reachable from the internet", Entries(s => s.IsOpen)),
            new("Only from the local network", Entries(s => s is { IsEnabled: true, IsOpen: false })),
            new("Turned off", Entries(s => !s.IsEnabled)),
        }.Where(g => g.Entries.Count > 0)];
        if (!Enum.IsDefined(View) || (View == ExposureView.Hosts && Hosts.Count == 0))
            View = ExposureView.Map;
        if (View == ExposureView.Map && Groups.Count > 0)
            Map = new(Groups.SelectMany(g => g.Entries));
    }
}
