using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Agents;

/// <summary>All agents. An Admin gets the commands for a new one here.</summary>
[Authorize(Capabilities.RunCollections)]
public sealed class ListAgentsModel(NexusDbContext db) : PageModel
{
    private const string Repository = "https://github.com/sockless-coding/sockless-nexus/releases/download";

    public List<AgentState> Rows { get; private set; } = [];

    /// <summary>Shown once, right after it was made.</summary>
    public string? Token { get; private set; }
    public string Server => $"{Request.Scheme}://{Request.Host}";
    public bool IsReachable => Request.IsHttps || Request.Host.Host is "localhost" or "127.0.0.1";
    public bool IsReleased => !AgentState.Version.EndsWith("-dev", StringComparison.Ordinal);

    public string Linux => $"curl -fsSLo sockless-nexus-agent {Repository}/{AgentState.Version}/sockless-nexus-agent-linux-$(uname -m | sed 's/x86_64/x64/;s/aarch64/arm64/')\nchmod +x sockless-nexus-agent\nsudo ./sockless-nexus-agent install --server {Server} --token {Token}";
    public string Windows => $"Invoke-WebRequest {Repository}/{AgentState.Version}/sockless-nexus-agent-win-x64.exe -OutFile sockless-nexus-agent.exe\n.\\sockless-nexus-agent.exe install --server {Server} --token {Token}";
    public string Container => $"docker run -d --name sockless-nexus-agent --network host --restart unless-stopped \\\n  -v sockless-nexus-agent:/data -e NEXUS_SERVER={Server} -e NEXUS_TOKEN={Token} \\\n  ghcr.io/sockless-coding/sockless-nexus-agent:{AgentState.Version}";

    public Task OnGetAsync(CancellationToken ct) => LoadAsync(ct);

    public async Task<IActionResult> OnPostInviteAsync(CancellationToken ct)
    {
        if (!User.Can(Capabilities.ManageSources))
            return Forbid();
        await db.Invitations.Where(i => i.ExpiresAt < DateTimeOffset.UtcNow).ExecuteDeleteAsync(ct);
        Token = AgentSecret.Create();
        db.Invitations.Add(new() { TokenHash = AgentSecret.Hash(Token) });
        db.Record(User, "agent.invited", "A new agent", null, null);
        await db.SaveChangesAsync(ct);
        await LoadAsync(ct);
        return Page();
    }

    private async Task LoadAsync(CancellationToken ct)
    {
        foreach (var (agent, source) in (await db.Agents.AsNoTracking().Join(db.Sources.AsNoTracking(), a => a.SourceId, s => s.Id, (a, s) => new { a, s }).OrderBy(x => x.s.Name).ToListAsync(ct)).Select(x => (x.a, x.s)))
            Rows.Add(new(agent, source, await db.Runs.AsNoTracking().Where(r => r.SourceId == source.Id).OrderByDescending(r => r.StartedAt).FirstOrDefaultAsync(ct)));
    }
}
