using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Sources;

[Authorize(Capabilities.ManageSources)]
public sealed class EditSourceModel(NexusDbContext db, IEnumerable<ICollector> collectors, SecretVault vault) : PageModel
{
    public sealed class SourceInput
    {
        [Required(ErrorMessage = "Enter a name."), StringLength(100)] public string Name { get; set; } = "";
        [Required(ErrorMessage = "Enter an address."), StringLength(300)] public string Address { get; set; } = "";
        [Range(1, 1440, ErrorMessage = "Enter a number from 1 to 1440.")] public int IntervalMinutes { get; set; } = 15;
        public Dictionary<string, string?> Fields { get; set; } = [];
    }

    [BindProperty(SupportsGet = true)] public Guid? Id { get; set; }
    [BindProperty(SupportsGet = true)] public SourceKind Kind { get; set; }
    [BindProperty] public SourceInput Input { get; set; } = new();
    public ICollector Collector { get; private set; } = null!;

    public async Task<IActionResult> OnGetAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } source)
            return NotFound();
        if (Id is null)
        {
            Input.Name = Collector.Label;
            return Page();
        }
        var stored = vault.Reveal(source.Fields);
        Input = new() { Name = source.Name, Address = source.Address, IntervalMinutes = source.IntervalMinutes, Fields = Collector.Fields.ToDictionary(f => f.Name, f => f.Secret ? null : stored.GetValueOrDefault(f.Name)) };
        return Page();
    }

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (await LoadAsync(ct) is not { } source)
            return NotFound();
        var address = Input.Address is null ? null : Collector.ParseAddress(Input.Address);
        if (address is null && Input.Address.OrNull() is not null)
            ModelState.AddModelError("Input.Address", "This is not an address that Nexus can use.");

        var stored = vault.Reveal(source.Fields);
        var moved = Id is not null && address != source.Address;
        var fields = new Dictionary<string, string>();
        foreach (var field in Collector.Fields.Where(f => f.IsFlag && Input.Fields.GetValueOrDefault(f.Name) == "true"))
            fields[field.Name] = "true";
        // Rights for changes are given together or not at all, and so is what is optional.
        bool IsLeftOut(Func<SourceField, bool> isPart) => Collector.Fields.Where(isPart).All(f => Input.Fields.GetValueOrDefault(f.Name).OrNull() is null);
        var (leavesOutChanges, leavesOutOptional) = (IsLeftOut(f => f.ForChanges), IsLeftOut(f => f.IsOptional));
        // With nothing but secrets, leaving them empty can only mean to keep them: the page can't show that they are there.
        if (Collector.Fields.Where(f => f.IsOptional).All(f => f.Secret) && !moved && Collector.Fields.Any(f => f.IsOptional && stored.ContainsKey(f.Name)))
            leavesOutOptional = false;
        foreach (var field in Collector.Fields.Where(f => !f.IsFlag && !(f.ForChanges && leavesOutChanges) && !(f.IsOptional && leavesOutOptional)))
        {
            var value = Input.Fields.GetValueOrDefault(field.Name).OrNull() ?? (field.Secret && !moved ? stored.GetValueOrDefault(field.Name) : null);
            if (value is null || value.Length > 4000 || value.Any(char.IsControl))
                ModelState.AddModelError($"Input.Fields[{field.Name}]", value is not null ? "This can't be right." : moved && field.Secret ? "Enter it again: it is only sent to the address it was entered for." : "This is needed.");
            else
                fields[field.Name] = value;
        }
        if (Collector.UsesSshKey)
            fields[SshKey.Field] = stored.GetValueOrDefault(SshKey.Field) ?? SshKey.Create();
        if (!ModelState.IsValid)
            return Page();

        var before = Id is null ? null : source.Snapshot();
        (source.Name, source.Address, source.IntervalMinutes) = (Input.Name.Trim(), address!, Input.IntervalMinutes);
        if (Id is null || moved || !fields.OrderBy(f => f.Key).SequenceEqual(stored.OrderBy(f => f.Key)))
            source.Fields = vault.Protect(fields);
        if (moved)
            (source.Pin, source.Enabled, source.ChangesEnabled, source.BackupsEnabled, source.SettledAt, source.IsUntrusted) = (null, false, false, false, null, false);
        (source.NextRunAt, source.Failures) = (DateTimeOffset.UtcNow, 0);
        if (Id is null)
            db.Sources.Add(source);
        db.Record(User, Id is null ? "source.created" : "source.updated", source.Name, before, source.Snapshot());
        await db.SaveChangesAsync(ct);
        return Redirect($"/sources/{source.Id}");
    }

    public async Task<IActionResult> OnPostDeleteAsync(CancellationToken ct)
    {
        ModelState.Clear();
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (Id is null || await LoadAsync(ct) is not { } source)
            return NotFound();
        db.Sources.Remove(source); // its devices stay, with what was last known about them
        db.Record(User, "source.deleted", source.Name, source.Snapshot(), null);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        this.Notify($"{source.Name} was deleted. Its devices are still there.");
        return Redirect("/sources");
    }

    private async Task<Source?> LoadAsync(CancellationToken ct)
    {
        var source = Id is not null ? await db.Sources.FirstOrDefaultAsync(s => s.Id == Id && s.Kind != SourceKind.Agent, ct) : Enum.IsDefined(Kind) && Kind != SourceKind.Agent ? new() { Kind = Kind } : null;
        if (source is not null)
        {
            Collector = collectors.Single(c => c.Kind == source.Kind);
            foreach (var field in Collector.Fields)
                Input.Fields.TryAdd(field.Name, null); // the page shows one input for each
        }
        return source;
    }
}
