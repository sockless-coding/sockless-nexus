using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Sources;

/// <summary>State and history of a source. Operators may start a run; the other handlers check for more.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class GetSourceModel(NexusDbContext db, CollectionRunner runner, SecretVault vault, ILogger<GetSourceModel> logger) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }

    public SourceState State { get; private set; } = null!;
    public string Label => runner.For(State.Source.Kind).Label;
    public string? PublicKey => User.Can(Capabilities.ManageSources) && vault.Reveal(State.Source.Fields).GetValueOrDefault(SshKey.Field) is { } key ? SshKey.PublicLine(key) : null;
    public List<CollectionRun> Runs { get; private set; } = [];
    public Snapshot? Tested { get; private set; }
    public string? TestError { get; private set; }

    /// <summary>A fingerprint that nobody accepted yet.</summary>
    public string? Offered { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostRunAsync(CancellationToken ct)
    {
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == Id && s.Enabled, ct) is not { } source)
            return NotFound();
        source.NextRunAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync(ct);
        runner.Wake();
        this.Notify("Collecting started. Load the page again to see the result.");
        return Redirect($"/sources/{Id}");
    }

    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        if (!await LoadAsync(ct))
            return NotFound();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(1));
        try
        {
            Tested = await runner.ReadAsync(State.Source, limit.Token);
        }
        catch (UntrustedSourceException e)
        {
            (TestError, Offered) = (e.Message, e.Fingerprint);
        }
        catch (SourceException e)
        {
            TestError = e.Message;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            TestError = "It took longer than a minute.";
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogError(e, "Testing a {Kind} source failed", State.Source.Kind);
            TestError = "Its answer could not be understood. The details are in the log of Nexus.";
        }
        return Page();
    }

    public Task<IActionResult> OnPostTrustAsync(string? fingerprint, CancellationToken ct) => fingerprint is { Length: > 0 and <= 200 }
        ? ChangeAsync("source.certificate-accepted", s => s.Pin = fingerprint, ct) : Task.FromResult<IActionResult>(BadRequest());
    public Task<IActionResult> OnPostEnableAsync(CancellationToken ct) => ChangeAsync("source.turned-on", s => s.Enabled = true, ct);
    public Task<IActionResult> OnPostDisableAsync(CancellationToken ct) => ChangeAsync("source.turned-off", s => s.Enabled = false, ct);

    private async Task<IActionResult> ChangeAsync(string action, Action<Source> change, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == Id, ct) is not { } source)
            return NotFound();
        var before = source.Snapshot();
        change(source);
        (source.NextRunAt, source.Failures) = (DateTimeOffset.UtcNow, 0);
        db.Record(User, action, source.Name, before, source.Snapshot());
        await db.SaveChangesAsync(ct);
        runner.Wake();
        return Redirect($"/sources/{Id}");
    }

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == Id, ct) is not { } source)
            return false;
        Runs = await db.Runs.AsNoTracking().Where(r => r.SourceId == Id).OrderByDescending(r => r.StartedAt).Take(20).ToListAsync(ct);
        State = new(source, Runs.FirstOrDefault(), runner.IsRunning(Id));
        return true;
    }
}
