using System.Text.Json;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Vulnerabilities;

namespace Sockless.Nexus.Features.Software;

/// <summary>Reads the lists of vulnerabilities once a day, and sooner when a machine has a package that wasn't looked for.</summary>
public sealed class RefreshVulnerabilities(IServiceScopeFactory scopes, DatabaseStartup database, VulnerabilityLists lists, IOptions<NexusOptions> options, ILogger<RefreshVulnerabilities> logger) : BackgroundService
{
    private static readonly TimeSpan Daily = TimeSpan.FromHours(24), Again = TimeSpan.FromHours(1), Round = TimeSpan.FromMinutes(5), Limit = TimeSpan.FromMinutes(15);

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
        Dictionary<string, HashSet<string>> wanted = [];
        List<(Guid Id, string Feed)> machines = [];
        await using (var scope = scopes.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
            foreach (var machine in await db.Machines.AsNoTracking().ToListAsync(ct))
                if (Domain.Vulnerabilities.FeedOf(machine) is { } feed)
                {
                    machines.Add((machine.SourceId, feed));
                    var items = await db.Software.AsNoTracking().Where(i => i.SourceId == machine.SourceId && i.Version != null).ToListAsync(ct);
                    (wanted.TryGetValue(feed, out var packages) ? packages : wanted[feed] = []).UnionWith(Domain.Vulnerabilities.Installed(machine, items).Keys);
                }
        }
        if (machines.Count == 0)
            return; // nothing is fetched for nobody

        var changed = await ReadAsync(VulnerabilityFeed.Exploited, [], now, ct) ? machines.Select(m => m.Id).ToHashSet() : [];
        foreach (var (feed, packages) in wanted)
            if (await ReadAsync(feed, packages, now, ct))
                changed.UnionWith(machines.Where(m => m.Feed == feed).Select(m => m.Id));
        foreach (var id in changed)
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
        catch (Exception e) when (!ct.IsCancellationRequested && e is HttpRequestException or IOException or JsonException or XmlException or OperationCanceledException or ICSharpCode.SharpZipLib.SharpZipBaseException)
        {
            feed.Problem = e is OperationCanceledException ? "It took too long." : e is HttpRequestException ? e.Message : "It could not be understood. The details are in the log of Nexus.";
            logger.LogWarning(e, "The list of vulnerabilities {Feed} could not be read", name);
        }
        await db.SaveChangesAsync(ct);
        return feed.Problem is null;
    }
}
