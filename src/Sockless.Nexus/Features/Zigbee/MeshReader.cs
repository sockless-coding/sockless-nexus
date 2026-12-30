using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Zigbee2Mqtt;

namespace Sockless.Nexus.Features.Zigbee;

/// <summary>Questions a Zigbee network after a person asked for it, once at a time for each. There is no schedule for it.</summary>
public sealed class MeshReader(IServiceScopeFactory scopes, CollectionRunner runner, Zigbee2MqttMesh zigbee, ILogger<MeshReader> logger) : IHostedService, IDisposable
{
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(20);

    private readonly CancellationTokenSource _stopping = new();
    private readonly ConcurrentDictionary<Guid, (DateTimeOffset Since, TaskCompletionSource Done)> _running = [];

    /// <summary>Since when it is being questioned, or null.</summary>
    public DateTimeOffset? RunningSince(Guid source) => _running.TryGetValue(source, out var run) ? run.Since : null;

    /// <returns>False when it is being questioned already.</returns>
    public bool Start(Source source)
    {
        var done = new TaskCompletionSource();
        if (!_running.TryAdd(source.Id, (DateTimeOffset.UtcNow, done)))
            return false;
        _ = Task.Run(async () =>
        {
            try
            {
                await RunAsync(source, _stopping.Token);
            }
            catch (OperationCanceledException)
            {
                // Nexus stops. What was known before stays.
            }
            catch (Exception e)
            {
                logger.LogError(e, "What a Zigbee network answered could not be saved");
            }
            finally
            {
                _running.TryRemove(source.Id, out _);
                done.SetResult();
            }
        }, CancellationToken.None);
        return true;
    }

    private async Task RunAsync(Source read, CancellationToken ct)
    {
        ZigbeeMeshFact? facts = null;
        string? problem = null;
        try
        {
            facts = await zigbee.AskAsync(runner.Connect(read), Patience, ct);
        }
        catch (SourceException e)
        {
            problem = e.Message;
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Questioning a Zigbee network failed");
            problem = "Its answer could not be understood. The details are in the log of Nexus.";
        }

        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<NexusDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        // Changed or removed in the meantime: the answer may be about another network.
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == read.Id, ct) is not { } source || source.Address != read.Address)
            return;
        if (await db.ZigbeeMeshes.FirstOrDefaultAsync(m => m.SourceId == read.Id, ct) is not { } mesh)
            db.ZigbeeMeshes.Add(mesh = new() { SourceId = read.Id });
        (mesh.Problem, mesh.TriedAt) = (problem, DateTimeOffset.UtcNow);
        if (facts is not null)
            (mesh.Facts, mesh.ReadAt) = (facts, mesh.TriedAt);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
    }

    public Task StartAsync(CancellationToken ct) => Task.CompletedTask;

    public async Task StopAsync(CancellationToken ct)
    {
        await _stopping.CancelAsync();
        await Task.WhenAll(_running.Values.Select(r => r.Done.Task)).WaitAsync(ct);
    }

    /// <summary>Only cancels, as <see cref="BackgroundService"/> does: a host can still stop it afterwards.</summary>
    public void Dispose() => _stopping.Cancel();
}
