using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.MachineBackups;

public enum BackupView { Machines, Without, Jobs, Stores }

/// <summary>What backup servers have, and what is missing. One view at a time.</summary>
[Authorize(Capabilities.View)]
public sealed class ListMachineBackupsModel(BackupReader backups) : PageModel
{
    [BindProperty(SupportsGet = true)] public BackupView View { get; set; }

    public BackupReader.Result Result { get; private set; } = null!;

    /// <summary>What needs attention comes first.</summary>
    public List<BackupReader.Entry> Entries { get; private set; } = [];
    public List<(BackupReader.Server Server, BackupJobFact Job)> Jobs { get; private set; } = [];
    public List<(BackupReader.Server Server, BackupStoreFact Store)> Stores { get; private set; } = [];

    /// <summary>Servers that were not read the last time.</summary>
    public List<Source> Late { get; private set; } = [];

    public async Task OnGetAsync(CancellationToken ct)
    {
        Result = await backups.ReadAsync(ct);
        Entries = [.. Result.Entries.OrderBy(e => e.Item.State?.IsProblem != true && !e.IsOld(Result.Days)).ThenBy(e => e.Machine?.Name ?? e.Item.Name, StringComparer.CurrentCultureIgnoreCase)];
        Jobs = [.. Result.Servers.SelectMany(s => s.Facts.Jobs.Select(j => (s, j))).OrderBy(x => x.j.IsDisabled || x.j.Result?.IsProblem != true).ThenBy(x => x.j.Name, StringComparer.CurrentCultureIgnoreCase)];
        Stores = [.. Result.Servers.SelectMany(s => s.Facts.Stores.Select(p => (s, p))).OrderBy(x => x.p.Space.Name, StringComparer.CurrentCultureIgnoreCase)];
        Late = [.. Result.Servers.Where(s => s.Source is { Enabled: false } or { Failures: > 0 } or { IsUntrusted: true } || s.IsLate).Select(s => s.Source)];
    }
}
