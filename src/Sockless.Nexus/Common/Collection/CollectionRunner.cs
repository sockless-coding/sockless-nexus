using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.Collection;

/// <summary>Collects from every source when it is due, one run at a time for each.</summary>
public sealed class CollectionRunner(IServiceScopeFactory scopes, DatabaseStartup database, IEnumerable<ICollector> collectors, SecretVault vault, ILogger<CollectionRunner> logger) : BackgroundService
{
    private static readonly TimeSpan RunLimit = TimeSpan.FromMinutes(5);
    private const int KeptRuns = 200;

    private readonly ConcurrentDictionary<Guid, Task> _running = [];
    private readonly SemaphoreSlim _wake = new(0);

    public bool IsRunning(Guid source) => _running.ContainsKey(source);

    /// <summary>Looks for work now instead of at the next round.</summary>
    public void Wake() => _wake.Release();

    public ICollector For(SourceKind kind) => collectors.Single(c => c.Kind == kind);

    public Task<Snapshot> ReadAsync(Source source, CancellationToken ct) => For(source.Kind).CollectAsync(Connect(source), ct);

    /// <summary>What it takes to read a source, without the rights that are only for changing it.</summary>
    public SourceConnection Connect(Source source)
    {
        var fields = For(source.Kind).Fields;
        return new(source.Address, vault.Reveal(source.Fields).Where(f => !Array.Exists(fields, x => x.Name == f.Key && x.ForChanges)).ToDictionary(), source.Pin);
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await database.Ready.WaitAsync(ct);
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                var now = DateTimeOffset.UtcNow;
                foreach (var id in await scope.ServiceProvider.GetRequiredService<NexusDbContext>().Sources.Where(s => s.Enabled && s.Kind != SourceKind.Agent && s.NextRunAt <= now).Select(s => s.Id).ToListAsync(ct))
                    if (!_running.ContainsKey(id))
                    {
                        var start = new TaskCompletionSource();
                        _running[id] = RunAfterAsync(start.Task, id, ct);
                        start.SetResult();
                    }
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Looking for sources that are due failed");
            }
            await _wake.WaitAsync(TimeSpan.FromSeconds(10), ct);
        }
    }

    private async Task RunAfterAsync(Task start, Guid id, CancellationToken ct)
    {
        await start;
        try
        {
            await RunAsync(id, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "The result of a collection could not be saved");
            await Task.Delay(TimeSpan.FromSeconds(30), ct); // it is still due
        }
        finally
        {
            _running.TryRemove(id, out _);
        }
    }

    private async Task RunAsync(Guid id, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id, ct) is not { } read)
            return;

        var started = DateTimeOffset.UtcNow;
        Snapshot? snapshot = null;
        string? problem = null;
        var untrusted = false;
        using (var limit = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            limit.CancelAfter(RunLimit);
            try
            {
                snapshot = await ReadAsync(read, limit.Token);
            }
            catch (SourceException e)
            {
                (problem, untrusted) = (e.Message, e is UntrustedSourceException);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                problem = $"It took longer than {RunLimit.TotalMinutes:0} minutes.";
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                logger.LogError(e, "Collecting from a {Kind} source failed", read.Kind);
                problem = "Its answer could not be understood. The details are in the log of Nexus.";
            }
        }

        // Nothing is held while waiting for the source: that can take minutes.
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        // Changed or removed in the meantime: what was read may be from another system.
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == id, ct) is not { Enabled: true } source || source.Address != read.Address || source.Fields != read.Fields || source.Pin != read.Pin)
            return;

        source.IsUntrusted = untrusted || (source.IsUntrusted && snapshot is null); // out of reach since then says nothing about it
        await SaveAsync(db, scope.ServiceProvider.GetRequiredService<Reconciler>(), source, snapshot, problem, started, ct);
        await transaction.CommitAsync(ct);
    }

    /// <summary>Stores what a source said, and that it did. Expects a transaction that holds <see cref="NexusLock.Inventory"/>.</summary>
    /// <param name="snapshot">Null when it said nothing, with the reason in <paramref name="problem"/>.</param>
    public static async Task SaveAsync(NexusDbContext db, Reconciler reconciler, Source source, Snapshot? snapshot, string? problem, DateTimeOffset started, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (snapshot is not null)
            await reconciler.ApplyAsync(source, snapshot, now, ct);
        if (snapshot?.IsComplete == true)
            source.SettledAt ??= now;
        source.Failures = snapshot is null ? source.Failures + 1 : 0;
        source.NextRunAt = now + source.Wait();
        db.Runs.Add(new()
        {
            SourceId = source.Id, StartedAt = started, EndedAt = now, Devices = snapshot?.Count ?? 0,
            Outcome = snapshot is null ? RunOutcome.Failed : snapshot.IsComplete ? RunOutcome.Complete : RunOutcome.Partial,
            Message = problem ?? (snapshot!.Problems.Count + snapshot.Notes.Count == 0 ? null : string.Join("\n", [.. snapshot.Problems, .. snapshot.Notes])),
        });
        await db.SaveChangesAsync(ct);
        await db.Runs.Where(r => r.SourceId == source.Id).OrderByDescending(r => r.StartedAt).Skip(KeptRuns).ExecuteDeleteAsync(ct);
    }
}
