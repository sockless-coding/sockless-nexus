using System.Globalization;

namespace Sockless.Nexus.Fakes;

public sealed class FakeVeeamObject(string name)
{
    public Guid Id { get; } = Guid.NewGuid();
    public string Name => name;
    public string Platform { get; init; } = "VMware";
    public List<(DateTimeOffset At, bool IsCorrupted, bool IsIncomplete, string Malware)> Points { get; } = [];
}

/// <summary>Answers like Veeam Backup &amp; Replication, as far as Nexus asks. Written from the specification of its REST API, not recorded from a real one.</summary>
public sealed class FakeVeeam : FakeHttps
{
    public const string User = @"VEEAM\nexus", Password = "made-up-password";
    private const string Bearer = "made-up-token";
    private static readonly Guid Repository = Guid.Parse("00000000-0000-4000-8000-000000000010"), Job = Guid.Parse("00000000-0000-4000-8000-000000000011");

    public List<FakeVeeamObject> Objects { get; } = [];

    /// <summary>The newest one it knows. It refuses those after it.</summary>
    public string Revision { get; set; } = "1.3-rev3";
    public string JobResult { get; set; } = "Success";
    public string JobStatus { get; set; } = "Inactive";
    public bool IsOnline { get; set; } = true;
    public bool FailsPoints { get; set; }

    /// <summary>How many it gives at once, whatever is asked.</summary>
    public int PageSize { get; set; } = 200;

    protected override async Task AnswerAsync(HttpContext context)
    {
        var (request, path) = (context.Request, context.Request.Path.Value!);
        var revision = request.Headers["x-api-version"].ToString();
        if (revision == "" || string.CompareOrdinal(revision, Revision) > 0)
        {
            context.Response.StatusCode = 400;
            return;
        }
        if (path == "/api/oauth2/token")
        {
            var form = await request.ReadFormAsync();
            if (form["grant_type"] == "password" && form["username"] == User && form["password"] == Password)
                await context.Response.WriteAsJsonAsync(new { access_token = Bearer, token_type = "bearer", expires_in = 900 });
            else
                context.Response.StatusCode = 401;
            return;
        }
        if (request.Headers.Authorization != "Bearer " + Bearer)
            context.Response.StatusCode = 401;
        else if (path == "/api/oauth2/logout")
            await context.Response.WriteAsJsonAsync(new { });
        else if (path == "/api/v1/serverInfo")
            context.Response.StatusCode = 403; // only for administrators
        else if (path.EndsWith("/restorePoints", StringComparison.Ordinal) && FailsPoints)
            context.Response.StatusCode = 500;
        else if (List(path) is { } all)
        {
            var skip = int.Parse(request.Query["skip"].ToString(), CultureInfo.InvariantCulture);
            var page = all.Skip(skip).Take(PageSize).ToList();
            await context.Response.WriteAsJsonAsync(new { data = page, pagination = new { total = all.Count, count = page.Count, skip, limit = PageSize } });
        }
        else
            context.Response.StatusCode = 404;
    }

    private List<object>? List(string path) => path switch
    {
        "/api/v1/jobs/states" => [new { id = Job, name = "Nightly", type = "VSphereBackup", description = "", status = JobStatus, lastResult = JobResult, lastRun = "2026-12-30T22:00:00+01:00", nextRun = "2026-12-31T22:00:00+01:00", repositoryName = "Main repository", objectsCount = Objects.Count }],
        "/api/v1/backupInfrastructure/repositories/states" =>
        [
            new { id = Repository, name = "Main repository", type = "LinuxLocal", description = "Made up", capacityGB = 1000.0, freeGB = 600.0, usedSpaceGB = 400.0, isOnline = IsOnline },
            new { id = Guid.Empty, name = "Cloud", type = "S3Compatible", description = "", capacityGB = 0.0, freeGB = 0.0, usedSpaceGB = 12.0, isOnline = true },
        ],
        "/api/v1/backupObjects" => [.. Objects.Select(o => new { id = o.Id, name = o.Name, type = "VM", platformName = o.Platform, platformId = Guid.Empty, restorePointsCount = o.Points.Count })],
        _ => Objects.Find(o => path == $"/api/v1/backupObjects/{o.Id}/restorePoints")?.Points.Select((p, at) => (object)new { id = $"{at}", name = "x", creationTime = p.At.ToString("O", CultureInfo.InvariantCulture), isCorrupted = p.IsCorrupted, isIncomplete = p.IsIncomplete, malwareStatus = p.Malware }).ToList(),
    };
}
