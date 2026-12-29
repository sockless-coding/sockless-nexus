using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Backups;

/// <summary>Copies of the configuration of one source, and whether they are made. Only for Admins, because of what is in them.</summary>
[Authorize(Capabilities.ManageSources)]
public sealed class ListBackupsModel(NexusDbContext db, ConfigBackupRunner backups, PasswordCheck passwords) : PageModel
{
    /// <summary>Without what is in it.</summary>
    public sealed record Row(Guid Id, DateTimeOffset TakenAt, DateTimeOffset CheckedAt, int Size, string? Note, int? Added, int? Removed);

    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }
    public Source Source { get; private set; } = null!;
    public IConfigReader Reader { get; private set; } = null!;
    public List<Row> Rows { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    /// <summary>From then on, secrets of the device are stored here. So it takes the password.</summary>
    public async Task<IActionResult> OnPostTurnOnAsync(string? password, CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        if (!await passwords.IsConfirmedAsync(this, password, $"Back up {Source.Name}", why: "Nexus then stores the passwords and keys that are in its configuration."))
            return Page();
        return await ChangeAsync("backups.turned-on", s => (s.BackupsEnabled, s.NextBackupAt, s.BackupProblem, s.BackupFailures) = (true, DateTimeOffset.UtcNow, null, 0), ct);
    }

    public Task<IActionResult> OnPostTurnOffAsync(CancellationToken ct) => ChangeAsync("backups.turned-off", s => (s.BackupsEnabled, s.BackupProblem, s.BackupFailures) = (false, null, 0), ct);

    public async Task<IActionResult> OnPostNowAsync(CancellationToken ct)
    {
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == Id && s.Enabled && s.BackupsEnabled, ct) is not { } source)
            return NotFound();
        source.NextBackupAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        backups.Wake();
        this.Notify("Making a backup. Load the page again to see the result.");
        return Redirect($"/sources/{Id}/backups");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        var count = await db.ConfigBackups.Where(b => b.SourceId == Id).ExecuteDeleteAsync(ct);
        db.Record(User, "backups.deleted", Source.Name, new { Count = count }, null);
        await db.SaveChangesAsync(ct);
        this.Notify("The copies were deleted.");
        return Redirect($"/sources/{Id}/backups");
    }

    private async Task<IActionResult> ChangeAsync(string action, Action<Source> change, CancellationToken ct)
    {
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == Id, ct) is not { } source || backups.For(source.Kind) is null)
            return NotFound();
        var before = source.Snapshot();
        change(source);
        db.Record(User, action, source.Name, before, source.Snapshot());
        await db.SaveChangesAsync(ct);
        backups.Wake();
        return Redirect($"/sources/{Id}/backups");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == Id, ct) is not { } source || backups.For(source.Kind) is not { } reader)
            return false;
        (Source, Reader) = (source, reader);
        Rows = await db.ConfigBackups.Where(b => b.SourceId == Id).OrderByDescending(b => b.TakenAt).Select(b => new Row(b.Id, b.TakenAt, b.CheckedAt, b.Size, b.Note, b.Added, b.Removed)).ToListAsync(ct);
        return true;
    }
}
