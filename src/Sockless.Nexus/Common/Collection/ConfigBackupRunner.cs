using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.Collection;

/// <summary>Copies the configuration of every source where an Admin turned that on, once a day. One at a time.</summary>
public sealed class ConfigBackupRunner(IServiceScopeFactory scopes, DatabaseStartup database, IEnumerable<IConfigReader> readers, CollectionRunner collections, SecretVault vault, ILogger<ConfigBackupRunner> logger) : BackgroundService
{
    private static readonly TimeSpan Every = TimeSpan.FromDays(1), Retry = TimeSpan.FromHours(1), Limit = TimeSpan.FromMinutes(3);
    private readonly SemaphoreSlim _wake = new(0);

    public IConfigReader? For(SourceKind kind) => readers.SingleOrDefault(r => r.Kind == kind);

    /// <summary>Looks for work now instead of at the next round.</summary>
    public void Wake() => _wake.Release();

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await database.Ready.WaitAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                List<Guid> due;
                await using (var scope = scopes.CreateAsyncScope())
                {
                    var now = DateTimeOffset.UtcNow;
                    due = await scope.ServiceProvider.GetRequiredService<NexusDbContext>().Sources.Where(s => s.Enabled && s.BackupsEnabled && s.NextBackupAt <= now).OrderBy(s => s.NextBackupAt).Select(s => s.Id).ToListAsync(ct);
                }
                foreach (var id in due)
                    await TakeAsync(id, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Making backups of configurations failed");
            }
            await _wake.WaitAsync(TimeSpan.FromSeconds(30), ct);
        }
    }

    private async Task TakeAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is not { } read || For(read.Kind) is not { } reader)
            return;

        string? text = null, problem = null;
        List<ConfigLine> lines = [];
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(Limit);
            try
            {
                text = await reader.ReadAsync(collections.Connect(read), limit.Token);
                lines = ConfigText.Lines(reader.Format, text);
            }
            catch (SourceException e)
            {
                problem = e.Message;
            }
            catch (FormatException e)
            {
                problem = $"What it gave is not a configuration. {e.Message}";
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                problem = $"It took longer than {Limit.TotalMinutes:0} minutes.";
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                // Only the kind of error: a message could have a part of the configuration in it.
                logger.LogError("Reading the configuration of a {Kind} source failed with {Error}", read.Kind, e.GetType().Name);
                problem = "Its answer could not be understood.";
            }
        }

        // Changed, turned off or removed in the meantime: what was read may be from another system.
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == id, ct) is not { Enabled: true, BackupsEnabled: true } source || source.Address != read.Address || source.Fields != read.Fields || source.Pin != read.Pin)
            return;
        var now = DateTimeOffset.UtcNow;
        source.BackupProblem = problem;
        source.BackupFailures = problem is null ? 0 : source.BackupFailures + 1;
        source.NextBackupAt = now + (problem is null ? Every : Retry);
        if (problem is null)
            await StoreAsync(db, source, reader.Format, text!, lines, now, ct);
        await db.SaveChangesAsync(ct);
        await db.ConfigBackups.Where(b => b.SourceId == id).OrderByDescending(b => b.TakenAt).Skip(ConfigBackup.Kept).ExecuteDeleteAsync(ct);
    }

    private async Task StoreAsync(NexusDbContext db, Source source, ConfigFormat format, string text, List<ConfigLine> lines, DateTimeOffset now, CancellationToken ct)
    {
        var last = await db.ConfigBackups.Where(b => b.SourceId == source.Id).OrderByDescending(b => b.TakenAt).FirstOrDefaultAsync(ct);
        (int Added, int Removed)? change = null;
        if (last is not null && (change = ConfigText.Count(ConfigText.Lines(last.Format, vault.RevealFile(last.Content)), lines)) is null)
        {
            last.CheckedAt = now;
            return;
        }
        db.ConfigBackups.Add(new()
        {
            SourceId = source.Id, Format = format, TakenAt = now, CheckedAt = now, Content = vault.ProtectFile(text), Size = text.Length, Note = ConfigText.Note(format, text), Added = change?.Added, Removed = change?.Removed,
        });
        if (change is not { } lately)
            return;
        // Everyone can read the history, so it only says that something changed.
        var device = (await db.Records.AsNoTracking().Where(r => r.SourceId == source.Id && r.DeviceId != null && r.MissingSince == null).ToListAsync(ct)).Where(r => r.Facts is { IsWhole: true, ParentKey: null }).Select(r => r.DeviceId).Distinct().ToList() is [var only]
            ? await db.Devices.AsNoTracking().Include(d => d.Interfaces).FirstOrDefaultAsync(d => d.Id == only, ct) : null;
        db.Events.Add(new() { At = now, Kind = EventKind.Changed, DeviceId = device?.Id, Subject = device?.Name ?? source.Name, Text = $"Its configuration changed since the last backup: {lately.Added} lines added, {lately.Removed} removed" });
    }
}
