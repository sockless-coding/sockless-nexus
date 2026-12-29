using System.Text;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Backups;

/// <summary>What changed in one copy, with secrets hidden, and the copy itself as a file.</summary>
[Authorize(Capabilities.ManageSources)]
public sealed class ShowBackupModel(NexusDbContext db, ConfigBackupRunner backups, SecretVault vault, PasswordCheck passwords) : PageModel
{
    private const int MaxLines = 2000;

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    [BindProperty(SupportsGet = true)] public Guid Backup { get; set; }
    public Source Source { get; private set; } = null!;
    public ConfigBackup Copy { get; private set; } = null!;
    public ConfigBackup? Before { get; private set; }
    public List<ConfigHunk> Hunks { get; private set; } = [];
    public bool IsCut { get; private set; }

    /// <summary>What Nexus itself changed there between the two copies.</summary>
    public List<Change> Changes { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    /// <summary>All of it, with the secrets: without them it could not be put back.</summary>
    public async Task<IActionResult> OnPostDownloadAsync(string? password, CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        if (!await passwords.IsConfirmedAsync(this, password, "Confirm", why: "The file holds the passwords and keys of the device, and is not encrypted."))
            return Page();
        if (password is not null)
        {
            // The dialog would stay open over a page that starts a download.
            this.Notify("Your password was right. Download the copy now.");
            return Redirect($"/sources/{Id}/backups/{Backup}");
        }
        db.Record(User, "backup.downloaded", Source.Name, null, new { Copy.TakenAt });
        await db.SaveChangesAsync(ct);
        Response.Headers.CacheControl = "no-store";
        var name = string.Concat(Source.Name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' ? c : '-'));
        return File(Encoding.UTF8.GetBytes(vault.RevealFile(Copy.Content)), "application/octet-stream", $"{name}-{Copy.TakenAt.UtcDateTime:yyyy-MM-dd-HHmm}.{backups.For(Source.Kind)?.Extension ?? "txt"}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.ConfigBackups.AsNoTracking().FirstOrDefaultAsync(b => b.Id == Backup && b.SourceId == Id, ct) is not { } copy)
            return false;
        (Copy, Source) = (copy, await db.Sources.AsNoTracking().SingleAsync(s => s.Id == Id, ct));
        Before = await db.ConfigBackups.AsNoTracking().Where(b => b.SourceId == Id && b.TakenAt < copy.TakenAt).OrderByDescending(b => b.TakenAt).FirstOrDefaultAsync(ct);
        if (Before is null)
            return true;
        var left = MaxLines;
        foreach (var hunk in ConfigText.Hunks(Lines(Before), Lines(copy)))
        {
            if (left <= 0)
            {
                IsCut = true;
                break;
            }
            IsCut = hunk.Lines.Count > left;
            Hunks.Add(hunk with { Lines = [.. hunk.Lines.Take(left)] });
            left -= hunk.Lines.Count;
        }
        Changes = await db.Changes.AsNoTracking().Where(c => c.SourceId == Id && c.StartedAt >= Before.CheckedAt && c.StartedAt <= copy.TakenAt && c.Outcome != ChangeOutcome.Failed).OrderBy(c => c.StartedAt).ToListAsync(ct);
        return true;

        List<ConfigLine> Lines(ConfigBackup backup) => ConfigText.Lines(backup.Format, vault.RevealFile(backup.Content));
    }
}
