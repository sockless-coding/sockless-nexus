using System.Text.Json;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Vulnerabilities;

namespace Sockless.Nexus.Features.Software;

/// <summary>Reads the lists of vulnerabilities, the releases of systems and the news of CERTs once a day, and sooner when a machine has a package that wasn't looked for.</summary>
public sealed class RefreshVulnerabilities(IServiceScopeFactory scopes, DatabaseStartup database, VulnerabilityLists lists, IOptions<NexusOptions> options, ILogger<RefreshVulnerabilities> logger) : BackgroundService
{
    private static readonly TimeSpan Daily = TimeSpan.FromHours(24), Again = TimeSpan.FromHours(1), Round = TimeSpan.FromMinutes(5), Limit = TimeSpan.FromMinutes(15), Kept = TimeSpan.FromDays(365);

    /// <summary>What changed is only listed for eight days.</summary>
    private static readonly TimeSpan TooLongAgo = TimeSpan.FromDays(7);
    private const int FirstYear = 2002;
    public static readonly string[] Publishers = ["CERT-EU", "CERT-SE"];

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!options.Value.VulnerabilityFeeds)
            return;
        await database.Ready.WaitAsync(ct);
        using var timer = new PeriodicTimer(Round);
        while (await timer.WaitForNextTickAsync(ct))
            try
            {
                await RefreshAsync(DateTimeOffset.UtcNow, ct);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Reading the lists of vulnerabilities failed");
            }
    }

    public async Task RefreshAsync(DateTimeOffset now, CancellationToken ct)
    {
        foreach (var publisher in Publishers)
            await ReadAdvisoriesAsync(publisher, now, ct);

        Dictionary<string, HashSet<string>> wanted = [];
        var hasImages = false;
        List<(Guid Id, string Feed)> machines = [];
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            hasImages = await db.ImageScans.AnyAsync(ct);
            foreach (var machine in await db.Machines.AsNoTracking().ToListAsync(ct))
                if (Domain.Vulnerabilities.FeedOf(machine) is { } feed)
                {
                    machines.Add((machine.SourceId, feed));
                    var items = await db.Software.AsNoTracking().Where(i => i.SourceId == machine.SourceId && i.Version != null).ToListAsync(ct);
                    (wanted.TryGetValue(feed, out var packages) ? packages : wanted[feed] = []).UnionWith(Domain.Vulnerabilities.Installed(machine, items).Keys);
                }
        }
        if (machines.Count == 0 && !hasImages)
            return; // nothing is fetched for nobody

        if (machines.Count > 0)
            foreach (var system in SystemRelease.Systems)
                await ReadReleasesAsync(system, now, ct);

        var changed = await ReadAsync(VulnerabilityFeed.Exploited, [], now, ct) ? machines.Select(m => m.Id).ToHashSet() : [];
        foreach (var (feed, packages) in wanted)
            if (await ReadAsync(feed, packages, now, ct))
                changed.UnionWith(machines.Where(m => m.Feed == feed).Select(m => m.Id));
        await MatchAsync(changed, ct);
        // The first time takes some minutes, so it doesn't hold up the rest.
        if (machines.Count > 0 && await ReadRatingsAsync(now, ct))
            await MatchAsync(machines.Select(m => m.Id), ct);
    }

    private async Task MatchAsync(IEnumerable<Guid> machines, CancellationToken ct)
    {
        foreach (var id in machines)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.LockAsync(NexusLock.Inventory, ct);
            await VulnerabilityMatcher.MatchAsync(db, id, ct);
            await transaction.CommitAsync(ct);
        }
    }

    /// <returns>Whether it was read. When that fails, what was known stays.</returns>
    private async Task<bool> ReadAsync(string name, HashSet<string> packages, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        var feed = await db.VulnerabilityFeeds.FirstOrDefaultAsync(f => f.Name == name, ct);
        var isNew = name != VulnerabilityFeed.Exploited && feed is not null && packages.Except(feed.Items).Any();
        if (feed is not null && (now - feed.TriedAt < Again || (feed.Problem is null && !isNew && now - feed.ReadAt < Daily)))
            return false;
        if (feed is null)
            db.VulnerabilityFeeds.Add(feed = new() { Name = name });
        feed.TriedAt = now;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            if (name == VulnerabilityFeed.Exploited)
                feed.Items = await lists.ReadExploitedAsync(limit.Token);
            else
            {
                var before = isNew ? [] : await db.KnownVulnerabilities.AsNoTracking().Where(v => v.Feed == name).ToListAsync(ct);
                var found = await lists.ReadAsync(name, packages, before, limit.Token);
                await using var transaction = await db.Database.BeginTransactionAsync(ct);
                await db.KnownVulnerabilities.Where(v => v.Feed == name).ExecuteDeleteAsync(ct);
                db.KnownVulnerabilities.AddRange(found);
                (feed.Items, feed.ReadAt, feed.Problem) = ([.. packages.Order(StringComparer.Ordinal)], now, null);
                await db.SaveChangesAsync(ct);
                await transaction.CommitAsync(ct);
                return true;
            }
            (feed.ReadAt, feed.Problem) = (now, null);
        }
        catch (Exception e) when (IsExpected(e, ct))
        {
            Failed(feed, e);
        }
        await db.SaveChangesAsync(ct);
        return feed.Problem is null;
    }

    private static bool IsExpected(Exception e, CancellationToken ct) => !ct.IsCancellationRequested
        && e is HttpRequestException or IOException or InvalidDataException or JsonException or XmlException or OperationCanceledException or ICSharpCode.SharpZipLib.SharpZipBaseException;

    private void Failed(VulnerabilityFeed feed, Exception e)
    {
        feed.Problem = e is OperationCanceledException ? "It took too long." : e is HttpRequestException ? e.Message : "It could not be understood. The details are in the log of Nexus.";
        logger.LogWarning(e, "The list {Feed} could not be read", feed.Name);
    }

    /// <summary>The list, when it is time to read it. Saved with what is saved next.</summary>
    private static async Task<VulnerabilityFeed?> DueAsync(NexusDbContext db, string name, DateTimeOffset now, CancellationToken ct)
    {
        var feed = await db.VulnerabilityFeeds.FirstOrDefaultAsync(f => f.Name == name, ct);
        if (feed is not null && (now - feed.TriedAt < Again || (feed.Problem is null && now - feed.ReadAt < Daily)))
            return null;
        if (feed is null)
            db.VulnerabilityFeeds.Add(feed = new() { Name = name });
        feed.TriedAt = now;
        return feed;
    }

    /// <summary>
    /// All years, always, so that it shows nothing about what is here. Each year is kept as soon as it is read: they are large, and
    /// one that breaks off is tried again alone.
    /// </summary>
    /// <returns>Whether anything was read.</returns>
    private async Task<bool> ReadRatingsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        if (await DueAsync(db, VulnerabilityFeed.Ratings, now, ct) is not { } feed)
            return false;
        // ReadAt is when the changes were last read. After a week without them, some were missed.
        if (now - feed.ReadAt > TooLongAgo)
            feed.Items = [];
        var problem = false;
        var years = Enumerable.Range(FirstYear, now.Year - FirstYear + 1).Select(y => y.ToString(System.Globalization.CultureInfo.InvariantCulture)).Except(feed.Items).ToList();
        foreach (var part in years.Append("modified"))
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Limit);
                if (await lists.ReadRatingsAsync(part, limit.Token) is not { } ratings)
                {
                    if (part != now.Year.ToString(System.Globalization.CultureInfo.InvariantCulture))
                        throw new HttpRequestException($"NVD has no file for {part}.");
                    continue; // the year has just begun
                }
                var (cves, severities) = (ratings.Keys.ToArray(), ratings.Values.Select(s => (int)s).ToArray());
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "Ratings" ("Cve", "Severity") SELECT * FROM unnest({cves}, {severities})
                    ON CONFLICT ("Cve") DO UPDATE SET "Severity" = excluded."Severity" WHERE "Ratings"."Severity" <> excluded."Severity"
                    """, ct);
                if (part == "modified")
                    feed.ReadAt = now;
                else
                    feed.Items = [.. feed.Items, part];
                await db.SaveChangesAsync(ct);
            }
            catch (Exception e) when (IsExpected(e, ct))
            {
                problem = true;
                Failed(feed, e);
            }
        if (!problem)
            feed.Problem = null;
        await db.SaveChangesAsync(ct);
        return true;
    }

    private async Task ReadReleasesAsync(string system, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        if (await DueAsync(db, SystemRelease.FeedOf(system), now, ct) is not { } feed)
            return;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            var found = await lists.ReadReleasesAsync(system, limit.Token);
            await using var transaction = await db.Database.BeginTransactionAsync(ct);
            await db.SystemReleases.Where(r => r.System == system).ExecuteDeleteAsync(ct);
            db.SystemReleases.AddRange(found);
            (feed.ReadAt, feed.Problem) = (now, null);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return;
        }
        catch (Exception e) when (IsExpected(e, ct))
        {
            Failed(feed, e);
        }
        await db.SaveChangesAsync(ct);
    }

    private async Task ReadAdvisoriesAsync(string publisher, DateTimeOffset now, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        if (await DueAsync(db, publisher, now, ct) is not { } feed)
            return;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Limit);
            var found = await lists.ReadAdvisoriesAsync(publisher, limit.Token);
            var urls = found.Select(a => a.Url).ToList();
            var known = await db.Advisories.Where(a => urls.Contains(a.Url)).ToDictionaryAsync(a => a.Url, ct);
            foreach (var advisory in found)
                if (known.TryGetValue(advisory.Url, out var old))
                    (old.Title, old.Summary, old.PublishedAt, old.Cves) = (advisory.Title, advisory.Summary, advisory.PublishedAt, advisory.Cves);
                else
                    db.Advisories.Add(advisory);
            (feed.ReadAt, feed.Problem) = (now, null);
            await db.Advisories.Where(a => a.PublishedAt < now - Kept).ExecuteDeleteAsync(ct);
        }
        catch (Exception e) when (IsExpected(e, ct))
        {
            Failed(feed, e);
        }
        await db.SaveChangesAsync(ct);
    }
}
