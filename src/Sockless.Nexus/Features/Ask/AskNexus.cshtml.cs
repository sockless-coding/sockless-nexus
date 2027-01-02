using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Ask;

/// <summary>A question in plain words, or something from another page to explain. Opening the page sends nothing.</summary>
[Authorize(Capabilities.AskModel)]
public sealed class AskNexusModel(NexusDbContext db, LanguageModel model, AnswerQuestion answers, Subjects subjects, UserManager<NexusUser> users) : PageModel
{
    public static readonly string[] Examples = ["What is wrong right now?", "Which machines have no recent backup?", "What changed in the last week?", "Which device takes the most with it when it goes down?"];

    [BindProperty(SupportsGet = true)] public QuestionAbout About { get; set; }
    [BindProperty(SupportsGet = true)] public string? Id { get; set; }
    [BindProperty] public string? Text { get; set; }

    public Subject? Subject { get; private set; }
    public ModelReady Model { get; private set; } = null!;
    public List<Question> Earlier { get; private set; } = [];

    public async Task<IActionResult> OnGetAsync(CancellationToken ct) => await LoadAsync(ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostAsync(CancellationToken ct)
    {
        if (!await LoadAsync(ct))
            return NotFound();
        if (Subject is null && Text.OrNull() is null)
            ModelState.AddModelError(nameof(Text), "Enter a question.");
        if (Text?.Length > Question.MaxLength)
            ModelState.AddModelError(nameof(Text), $"At most {Question.MaxLength} characters.");
        if (Model.Obstacle is { } obstacle)
            ModelState.AddModelError("", obstacle);
        if (!ModelState.IsValid)
            return Page();

        var question = new Question { UserId = UserId, About = About, AboutId = Subject is null ? null : Id, Text = Subject?.Title ?? Text!.Trim() };
        if (await answers.StartAsync(question, ct) is not null)
            return Redirect($"/ask/{question.Id}");
        ModelState.AddModelError("", "Too much is waiting for the language model. Try again in a few minutes.");
        return Page();
    }

    private Guid UserId => Guid.Parse(users.GetUserId(User)!);

    private async Task<bool> LoadAsync(CancellationToken ct)
    {
        Model = await model.ReadyAsync(ct);
        if (About != QuestionAbout.Nothing && (Subject = await subjects.FindAsync(User, About, Id, ct)) is null)
            return false;
        var user = UserId;
        Earlier = await db.Questions.AsNoTracking().Where(q => q.UserId == user).OrderByDescending(q => q.AskedAt).ToListAsync(ct);
        return true;
    }
}
