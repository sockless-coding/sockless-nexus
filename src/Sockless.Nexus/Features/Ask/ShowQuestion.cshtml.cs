using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Ask;

/// <summary>The answer, with what was looked up for it. Only for who asked, so not for an Admin either.</summary>
[Authorize(Capabilities.AskModel)]
public sealed class ShowQuestionModel(NexusDbContext db, UserManager<NexusUser> users) : PageModel
{
    public Question Question { get; private set; } = null!;
    public bool IsBusy => AnswerQuestion.IsBusy(Question);

    public async Task<IActionResult> OnGetAsync(Guid id, CancellationToken ct) => await FindAsync(id, ct) ? Page() : NotFound();

    public async Task<IActionResult> OnPostDeleteAsync(Guid id, CancellationToken ct)
    {
        if (!await FindAsync(id, ct))
            return NotFound();
        await db.Questions.Where(q => q.Id == id).ExecuteDeleteAsync(ct);
        this.Notify("The question was deleted.");
        return Redirect("/ask");
    }

    private async Task<bool> FindAsync(Guid id, CancellationToken ct)
    {
        var user = Guid.Parse(users.GetUserId(User)!);
        if (await db.Questions.AsNoTracking().SingleOrDefaultAsync(q => q.Id == id && q.UserId == user, ct) is not { } question)
            return false;
        Question = question;
        return true;
    }
}
