using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Sources;

/// <summary>State and history of a source. Operators may start a run; the other handlers check for more.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class GetSourceModel(NexusDbContext db, CollectionRunner runner, SecretVault vault, DeviceChanger changer, PasswordCheck passwords, ConfigBackupRunner backups, IOptions<NexusOptions> options, ILogger<GetSourceModel> logger) : PageModel
{
    [BindProperty(SupportsGet = true)] public Guid Id { get; set; }

    public SourceState State { get; private set; } = null!;
    public string Label => runner.For(State.Source.Kind).Label;
    public string? PublicKey => User.Can(Capabilities.ManageSources) && vault.Reveal(State.Source.Fields).GetValueOrDefault(SshKey.Field) is { } key ? SshKey.PublicLine(key) : null;
    public bool CanBackUp => backups.For(State.Source.Kind) is not null;
    public IChanger? Changer => changer.For(State.Source.Kind);
    public List<CollectionRun> Runs { get; private set; } = [];
    public Snapshot? Tested { get; private set; }
    public string? TestError { get; private set; }

    /// <summary>A fingerprint that nobody accepted yet.</summary>
    public string? Offered { get; private set; }

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostRunAsync(CancellationToken ct)
    {
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == Id && s.Enabled && s.Kind != SourceKind.Agent, ct) is not { } source)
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
        ? ChangeAsync("source.certificate-accepted", s => (s.Pin, s.IsUntrusted) = (fingerprint, false), ct) : Task.FromResult<IActionResult>(BadRequest());
    public Task<IActionResult> OnPostEnableAsync(CancellationToken ct) => ChangeAsync("source.turned-on", s => s.Enabled = true, ct);
    public Task<IActionResult> OnPostDisableAsync(CancellationToken ct) => ChangeAsync("source.turned-off", s => s.Enabled = false, ct);
    public Task<IActionResult> OnPostStopChangesAsync(CancellationToken ct) => ChangeAsync("source.changes-off", s => s.ChangesEnabled = false, ct);

    /// <summary>The step after which Nexus can do harm, so it takes the password, and a second factor unless that is turned off.</summary>
    public async Task<IActionResult> OnPostAllowChangesAsync(string? password, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        if (!await LoadAsync(ct) || Changer is null)
            return NotFound();
        try
        {
            await ChangeRules.CheckAccountAsync(db, options.Value, User, ct);
            if (!State.Source.Enabled)
                throw new ChangeRefusedException("Turn this source on first.");
        }
        catch (ChangeRefusedException e)
        {
            ModelState.AddModelError("", e.Message);
            return Page();
        }
        return await passwords.IsConfirmedAsync(this, password, $"Allow changes on {State.Source.Name}") ? await ChangeAsync("source.changes-on", s => s.ChangesEnabled = true, ct) : Page();
    }

    private async Task<IActionResult> ChangeAsync(string action, Action<Source> change, CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        if (await db.Sources.FirstOrDefaultAsync(s => s.Id == Id && s.Kind != SourceKind.Agent, ct) is not { } source)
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
        if (await db.Sources.AsNoTracking().FirstOrDefaultAsync(s => s.Id == Id && s.Kind != SourceKind.Agent, ct) is not { } source)
            return false;
        Runs = await db.Runs.AsNoTracking().Where(r => r.SourceId == Id).OrderByDescending(r => r.StartedAt).Take(20).ToListAsync(ct);
        State = new(source, Runs.FirstOrDefault(), runner.IsRunning(Id));
        return true;
    }
}
