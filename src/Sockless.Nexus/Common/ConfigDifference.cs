using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>What changed between a copy of a configuration and the one before it. Secrets are hidden in all of it.</summary>
/// <param name="Before">Null for the oldest copy.</param>
/// <param name="IsCut">There was more.</param>
/// <param name="Changes">What Nexus itself changed there between the two copies.</param>
public sealed record ConfigDifference(Source Source, ConfigBackup Copy, ConfigBackup? Before, List<ConfigHunk> Hunks, bool IsCut, List<Change> Changes)
{
    private const int MaxLines = 2000;

    /// <returns>Null when there is no such copy.</returns>
    public static async Task<ConfigDifference?> ReadAsync(NexusDbContext db, SecretVault vault, Guid backup, CancellationToken ct)
    {
        if (await db.ConfigBackups.AsNoTracking().FirstOrDefaultAsync(b => b.Id == backup, ct) is not { } copy)
            return null;
        var source = await db.Sources.AsNoTracking().SingleAsync(s => s.Id == copy.SourceId, ct);
        if (await db.ConfigBackups.AsNoTracking().Where(b => b.SourceId == source.Id && b.TakenAt < copy.TakenAt).OrderByDescending(b => b.TakenAt).FirstOrDefaultAsync(ct) is not { } before)
            return new(source, copy, null, [], false, []);
        List<ConfigHunk> hunks = [];
        var (left, isCut) = (MaxLines, false);
        foreach (var hunk in ConfigText.Hunks(Lines(before), Lines(copy)))
        {
            if (left <= 0)
            {
                isCut = true;
                break;
            }
            isCut = hunk.Lines.Count > left;
            hunks.Add(hunk with { Lines = [.. hunk.Lines.Take(left)] });
            left -= hunk.Lines.Count;
        }
        return new(source, copy, before, hunks, isCut, await db.Changes.AsNoTracking().Where(c => c.SourceId == source.Id && c.StartedAt >= before.CheckedAt && c.StartedAt <= copy.TakenAt && c.Outcome != ChangeOutcome.Failed).OrderBy(c => c.StartedAt).ToListAsync(ct));

        List<ConfigLine> Lines(ConfigBackup backup) => ConfigText.Lines(backup.Format, vault.RevealFile(backup.Content));
    }
}
