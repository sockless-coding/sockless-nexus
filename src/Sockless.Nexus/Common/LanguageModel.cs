using System.Threading.Channels;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.LanguageModels;

namespace Sockless.Nexus.Common;

/// <param name="IsOn">An Admin set one up.</param>
/// <param name="Obstacle">Why it can't be asked now, for people. Null when it can.</param>
public sealed record ModelReady(bool IsOn, string? Obstacle, string Model)
{
    public bool CanAsk => IsOn && Obstacle is null;
}

/// <summary>
/// The language model that an Admin chose, if any. Nothing may depend on it. It is asked one thing at a time, in the background, because
/// a computer at home takes its time.
/// </summary>
public sealed class LanguageModel(IServiceScopeFactory scopes, SecretVault vault, ILogger<LanguageModel> logger) : BackgroundService
{
    /// <summary>After this, what was asked isn't coming any more, such as after a restart.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(15);

    private const int MaxWaiting = 20;
    private static readonly TimeSpan Remembered = TimeSpan.FromSeconds(20);

    /// <summary>How long a page waits for the server.</summary>
    public static readonly TimeSpan Look = TimeSpan.FromSeconds(3);

    private readonly Channel<Func<IServiceProvider, CancellationToken, Task>> _work = Channel.CreateBounded<Func<IServiceProvider, CancellationToken, Task>>(MaxWaiting);
    private (ModelReady Ready, DateTimeOffset At)? _known;
    private bool? _isOn;

    /// <summary>Does this after what was asked before. False when too much is waiting already.</summary>
    public bool Start(Func<IServiceProvider, CancellationToken, Task> work) => _work.Writer.TryWrite(work);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await foreach (var work in _work.Reader.ReadAllAsync(ct))
        {
            try
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(Lifetime);
                await using var scope = scopes.CreateAsyncScope();
                await work(scope.ServiceProvider, limit.Token);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Something for the language model failed ({Type})", e.GetType().Name); // without the text, which can have names in it
            }
        }
    }

    /// <summary>For pages, so it doesn't take long and is remembered for a moment.</summary>
    public async Task<ModelReady> ReadyAsync(CancellationToken ct)
    {
        if (_known is { } known && DateTimeOffset.UtcNow - known.At < Remembered)
            return known.Ready;
        var ready = await LookAsync(ct);
        _known = (ready, DateTimeOffset.UtcNow);
        return ready;
    }

    /// <summary>After the settings changed.</summary>
    public void Forget() => (_known, _isOn) = (null, null);

    /// <summary>Whether an Admin set one up. For pages that only link to it: this contacts nothing, so it never makes them slow.</summary>
    public async Task<bool> IsOnAsync(CancellationToken ct) => _isOn ??= await ServerAsync(ct) is not null;

    private async Task<ModelReady> LookAsync(CancellationToken ct)
    {
        if (await ServerAsync(ct) is not { } server)
            return new(false, "No language model is set up.", "");
        try
        {
            using var talk = new ModelTalk(ConnectionOf(server), patience: Look);
            var obstacle = ObstacleOf(await talk.StateAsync(ct), server);
            return new(true, obstacle, talk.Model);
        }
        catch (SourceException e)
        {
            return new(true, $"The language model can't be asked now. {e.Message}", server.Model);
        }
    }

    public static string? ObstacleOf(ModelState state, ModelServer server) => state switch
    {
        ModelState.Loaded => null,
        ModelState.NotLoaded => $"The model {server.Model} isn't loaded now.",
        ModelState.Missing => $"The server has no model {server.Model}.",
        _ => server.AskWhenUnknown ? null : "The server doesn't say whether the model is loaded, and an Admin hasn't allowed asking it then.",
    };

    /// <summary>A conversation. It looks again whether the model may be asked, because that can be a while ago.</summary>
    /// <exception cref="SourceException">It can't be asked now.</exception>
    public async Task<ModelTalk> OpenAsync(string system, IEnumerable<ModelTool>? tools, CancellationToken ct)
    {
        Forget();
        var ready = await ReadyAsync(ct);
        if (ready.Obstacle is { } obstacle)
            throw new SourceException(obstacle);
        if (await ServerAsync(ct) is not { } server)
            throw new SourceException("No language model is set up.");
        return new(ConnectionOf(server) with { Model = ready.Model }, system, tools);
    }

    public ModelConnection ConnectionOf(ModelServer server) => new(server.Api, server.Address, server.Model, server.ProtectedKey == "" ? null : vault.RevealText(server.ProtectedKey), server.Pin);

    private async Task<ModelServer?> ServerAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<NexusDbContext>().ModelServers.AsNoTracking().SingleOrDefaultAsync(ct) is { Api: not ModelApi.Off } server ? server : null;
    }

    /// <summary>One line of what it is told. Devices choose their own names, so nothing in them may look like a line of its own.</summary>
    public static string Line(string text, int most = 200)
    {
        text = string.Concat(text.Select(c => char.IsControl(c) ? ' ' : c)).Trim();
        return text.Length > most ? text[..(most - 1)] + "…" : text;
    }

    /// <summary>It is asked for plain text, and doesn't always listen.</summary>
    public static string Plain(string text, int most = 6000)
    {
        text = string.Join('\n', text.ReplaceLineEndings("\n").Split('\n').Select(l => l.TrimEnd().TrimStart('#').Replace("**", "").Replace("`", ""))).Trim();
        return text.Length > most ? text[..(most - 1)] + "…" : text;
    }
}
