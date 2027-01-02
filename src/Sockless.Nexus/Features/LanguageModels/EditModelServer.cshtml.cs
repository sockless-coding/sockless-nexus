using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.LanguageModels;

namespace Sockless.Nexus.Features.LanguageModels;

/// <summary>Which language model may be asked, and where. Its key is never shown again.</summary>
[Authorize(Capabilities.ManageModel)]
public sealed class EditModelServerModel(NexusDbContext db, SecretVault vault, LanguageModel model) : PageModel
{
    private static readonly TimeSpan TestTime = TimeSpan.FromSeconds(90);

    public sealed class ServerInput
    {
        [EnumDataType(typeof(ModelApi))] public ModelApi Api { get; set; }
        [StringLength(300)] public string? Address { get; set; }
        public bool AllowHttp { get; set; }
        [StringLength(200)] public string? Model { get; set; }
        [StringLength(1000)] public string? Key { get; set; }
        public bool RemoveKey { get; set; }
        public bool AskWhenUnknown { get; set; }

        /// <summary>A certificate that was accepted in the form, and the address that showed it.</summary>
        [RegularExpression("^[0-9A-Fa-f]{64}$")] public string? AcceptedPin { get; set; }
        [StringLength(300)] public string? AcceptedFor { get; set; }
    }

    [BindProperty] public ServerInput Input { get; set; } = new();
    public ModelServer? Server { get; private set; }

    /// <summary>An unknown certificate that the test met.</summary>
    public string? Offered { get; private set; }

    /// <summary>What the server has, to choose from. Empty when that isn't known: then the name is typed.</summary>
    public List<ServerModel> Models { get; private set; } = [];

    /// <summary>Why there is no list.</summary>
    public string? ListProblem { get; private set; }

    /// <summary>An unknown certificate that asking for the list met.</summary>
    public string? ListPin { get; private set; }

    public async Task OnGetAsync(CancellationToken ct)
    {
        await LoadAsync(ct);
        if (Server is { Api: not ModelApi.Off } server)
            await ListAsync(model.ConnectionOf(server), ct);
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        Server = await db.ModelServers.SingleOrDefaultAsync(ct);
        if (Server is { } server)
            Input = new() { Api = server.Api, Address = server.Address, AllowHttp = server.Address != "" && !PinnedHttp.IsEncrypted(server.Address), Model = server.Model, AskWhenUnknown = server.AskWhenUnknown };
    }

    /// <summary>Asks the server in the form what it has, before anything is saved.</summary>
    public async Task<IActionResult> OnPostModelsAsync(CancellationToken ct)
    {
        Server = await db.ModelServers.SingleOrDefaultAsync(ct);
        var address = CheckAddress();
        CheckKey();
        if (Input.Api == ModelApi.Off)
            ListProblem = "Choose an API first.";
        else if (!ModelState.IsValid)
            ListProblem = string.Join(" ", ModelState.Values.SelectMany(v => v.Errors).Select(e => e.ErrorMessage));
        else
            await ListAsync(new(Input.Api, address!, "", KeyFor(address!), PinFor(address!)), ct);
        ModelState.Clear();
        return Page();
    }

    private async Task ListAsync(ModelConnection connection, CancellationToken ct)
    {
        try
        {
            using var talk = new ModelTalk(connection, patience: LanguageModel.Look);
            Models = [.. (await talk.ModelsAsync(ct)).OrderByDescending(m => m.IsLoaded == true).ThenBy(m => m.Name, StringComparer.OrdinalIgnoreCase)];
            if (Models.Count == 0)
                ListProblem = "The server doesn't say which models it has. Enter the name.";
            if (Input.Model.OrNull() is { } name && ModelTalk.Find(Models, name.Trim()) is { } found)
                Input.Model = found.Name;
        }
        catch (SourceException e)
        {
            (ListProblem, ListPin) = (e.Message, (e as UntrustedSourceException)?.Fingerprint);
            if (ListPin is not null)
                (Input.AcceptedPin, Input.AcceptedFor) = (null, connection.Address);
        }
    }

    private string? CheckAddress()
    {
        var address = ParseAddress(Input.Address ?? "");
        if (address is null)
            ModelState.AddModelError("Input.Address", "Enter the address of the server, such as https://models.example.com.");
        else if (!PinnedHttp.IsEncrypted(address) && !Input.AllowHttp)
            ModelState.AddModelError("Input.Address", "This is HTTP. Everyone on the way can read what is sent. Use HTTPS, or allow it below.");
        return address;
    }

    private void CheckKey()
    {
        if (Input.Key?.Any(c => char.IsControl(c) || c > 126) == true)
            ModelState.AddModelError("Input.Key", "This can't be a key.");
    }

    // The key and the accepted certificate belong to the server that they were entered for.
    private string? KeyFor(string address) => Input.Key.OrNull()
        ?? (Server is { ProtectedKey: not "" } server && server.Address == address && !Input.RemoveKey ? vault.RevealText(server.ProtectedKey) : null);

    private string? PinFor(string address) => Input.AcceptedPin is { } accepted && Input.AcceptedFor == address ? accepted : Server?.Address == address ? Server.Pin : null;

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        Server = await db.ModelServers.SingleOrDefaultAsync(ct);
        var server = Server ?? new();
        var before = server.Snapshot();
        if (Input.Api == ModelApi.Off)
        {
            (server.Api, server.ProtectedKey, server.Pin) = (ModelApi.Off, "", null);
            ModelState.Clear();
        }
        else
        {
            var address = CheckAddress();
            if (Input.Model.OrNull() is not { } name || name.Any(char.IsControl))
                ModelState.AddModelError("Input.Model", "Choose a model, or enter its name.");
            CheckKey();
            if (!ModelState.IsValid)
                return Page();

            (server.Pin, server.ProtectedKey) = (PinFor(address!), KeyFor(address!) is { } key ? vault.ProtectText(key) : "");
            (server.Api, server.Address, server.Model, server.AskWhenUnknown) = (Input.Api, address!, Input.Model!.Trim(), Input.AskWhenUnknown);
        }

        if (Server is null)
            db.ModelServers.Add(server);
        db.Record(User, "model.updated", "Language model", before, server.Snapshot());
        await db.SaveChangesAsync(ct);
        model.Forget();
        this.Notify(server.Api == ModelApi.Off ? "Saved. Nexus asks no language model." : "Saved. Test it to see whether it answers.");
        return Redirect("/language-model");
    }

    /// <summary>Sends nothing about the network.</summary>
    public async Task<IActionResult> OnPostTestAsync(CancellationToken ct)
    {
        ModelState.Clear();
        await LoadAsync(ct);
        if (Server is not { Api: not ModelApi.Off } server)
            return BadRequest();
        model.Forget();
        try
        {
            using var talk = new ModelTalk(model.ConnectionOf(server), "Answer with one short sentence.", patience: TestTime);
            if (LanguageModel.ObstacleOf(await talk.StateAsync(ct), server) is { } obstacle)
            {
                await ListAsync(model.ConnectionOf(server), ct);
                ModelState.AddModelError("", obstacle);
                return Page();
            }
            talk.Say("Say that you are ready.");
            var answer = await talk.AnswerAsync(ct);
            this.Notify($"It works. The model says: {LanguageModel.Line(answer.Text)}");
            return Redirect("/language-model");
        }
        catch (SourceException e)
        {
            Offered = (e as UntrustedSourceException)?.Fingerprint;
            ModelState.AddModelError("", e.Message);
            return Page();
        }
    }

    public async Task<IActionResult> OnPostTrustAsync(string? fingerprint, CancellationToken ct)
    {
        if (fingerprint is not { Length: 64 } || !fingerprint.All(char.IsAsciiHexDigit) || await db.ModelServers.SingleOrDefaultAsync(ct) is not { Api: not ModelApi.Off } server)
            return BadRequest();
        var before = server.Snapshot();
        server.Pin = fingerprint;
        db.Record(User, "model.certificate-accepted", "Language model", before, server.Snapshot());
        await db.SaveChangesAsync(ct);
        model.Forget();
        this.Notify("The certificate was accepted.");
        return Redirect("/language-model");
    }

    /// <summary>HTTPS unless somebody writes http. Many programs want the address with /v1, so that works too.</summary>
    public static string? ParseAddress(string text)
    {
        text = text.Trim().TrimEnd('/');
        if (text == "")
            return null;
        if (!text.Contains("://"))
            text = "https://" + text;
        return PinnedHttp.ParseAnyAddress(text.EndsWith("/v1", StringComparison.OrdinalIgnoreCase) ? text[..^3] : text, 80);
    }
}
