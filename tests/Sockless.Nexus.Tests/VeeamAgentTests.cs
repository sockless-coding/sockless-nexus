using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Agent;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Agents;
using Sockless.Nexus.Features.Alerts;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Tests;

/// <summary>What the agent reads from the PowerShell module of Veeam, and what Nexus makes of it. The module is a stand-in with made-up answers.</summary>
public sealed class VeeamAgentTests(PostgresFixture postgres) : IAsyncDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow, Day = new(2026, 12, 30, 21, 0, 0, TimeSpan.Zero);
    private static readonly string Module = Path.Combine(AppContext.BaseDirectory, "FakeVeeamModule");
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    public ValueTask DisposeAsync() => _app.DisposeAsync();

    /// <summary>Both kinds on Windows, and PowerShell 7 elsewhere.</summary>
    public static TheoryData<string> Shells() => [.. OperatingSystem.IsWindows() ? (string[])["powershell", "pwsh"] : ["pwsh"]];

    private static Tool.Runner With(string? modules, bool refuses = false) => (program, arguments) =>
    {
        var start = new ProcessStartInfo(program, arguments) { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        start.Environment.Remove("PSModulePath"); // each PowerShell has its own
        if (modules is not null)
            start.Environment["PSModulePath"] = modules + Path.PathSeparator + (program == "powershell" ? Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\Modules") : "");
        if (refuses)
            start.Environment["FAKE_VEEAM_REFUSES"] = "1";
        try
        {
            using var process = Process.Start(start)!;
            process.StandardInput.Close();
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            return new(process.ExitCode, output, error.GetAwaiter().GetResult());
        }
        catch (System.ComponentModel.Win32Exception)
        {
            Assert.Skip($"There is no {program} here.");
            throw;
        }
    };

    [Theory]
    [MemberData(nameof(Shells))]
    public void The_script_reads_jobs_repositories_and_the_newest_of_each_machine(string shell)
    {
        var found = VeeamReader.Look(With(Module), [shell]);
        Assert.Equal(("Veeam Backup & Replication", "13.0.0.1"), (found.Product, found.Version));
        Assert.Equal(["Main repository 1000 600 True", "Without a limit   True", "Part of large 1000 50 False"], found.Stores.Select(s => $"{s.Name} {s.SizeBytes} {s.FreeBytes} {s.IsOnline}"));
        // Nightly runs now, so what counts is how the run before that ended.
        Assert.Equal(["Laptops Failed False False", "Elsewhere Success False False", "Nightly Warning True False", "No longer used Unknown False True"], found.Jobs.Select(j => $"{j.Name} {j.Result} {j.IsRunning} {j.IsDisabled}"));
        Assert.Equal([Day, null, Day, null], found.Jobs.Select(j => j.LastRunAt));
        // A replica is no backup, and a name can change.
        Assert.Equal(["mail 1 True VMware Backup", "web, renamed é 2 False VMware Backup"], found.Items.OrderBy(i => i.Name).Select(i => $"{i.Name} {i.Count} {i.IsDamaged} {i.What}"));
        Assert.Equal([Day.AddDays(-1), Day], found.Items.OrderBy(i => i.Name).Select(i => i.LastAt));

        Assert.Contains("no Backup Administrator", Assert.Throws<AgentException>(() => VeeamReader.Look(With(Module, refuses: true), [shell])).Message);
        Assert.Contains("PowerShell 7", Assert.Throws<AgentException>(() => VeeamReader.Look(With(null), [shell])).Message); // it has no such module
    }

    [Fact]
    public void Tries_the_other_powershell_only_when_the_module_is_not_for_the_first()
    {
        List<string> asked = [];
        BackupServerReport Look(int first) => VeeamReader.Look((program, _) =>
        {
            asked.Add(program);
            return program == "old" ? new(first, "", "no") : new(0, """{"product":"Veeam","stores":[],"jobs":[],"items":[]}""", "");
        }, ["old", "new"]);
        Assert.NotNull(Look(VeeamReader.NoModule).ReadAt);
        Assert.Equal(["old", "new"], asked);
        asked.Clear();
        Assert.Throws<AgentException>(() => Look(1));
        Assert.Equal(["old"], asked);
        Assert.DoesNotContain("ForceAcceptTlsCertificate", VeeamReader.Script);
    }

    [Fact]
    public void The_agent_passes_on_what_the_task_found()
    {
        var path = Path.GetTempFileName();
        try
        {
            AgentReport Read() => VeeamReader.Add(new(), path, Now);
            void Write(FoundInVeeam found) => File.WriteAllText(path, JsonSerializer.Serialize(found, AgentJson.Default.FoundInVeeam));
            var server = new BackupServerReport("Veeam") { ReadAt = Now.AddHours(-1), Items = [new("a", "web")] };

            Write(new(Now.AddHours(-1), null, server));
            Assert.Equal((0, "web"), (Read().Problems.Count, Read().Backups!.Items.Single().Name));
            Write(new(Now.AddDays(-1), null, server)); // the task stopped
            Assert.Contains("Task Scheduler", Read().Problems.Single());
            Assert.Single(Read().Backups!.Items);
            Write(new(Now, "Access is denied.", null));
            Assert.Equal(("Access is denied.", null), (Read().Problems.Single(), Read().Backups!.ReadAt));
            File.WriteAllText(path, "{");
            Assert.Equal((1, null), (Read().Problems.Count, Read().Backups!.ReadAt));
            Write(new(Now, null, server with { Items = [.. Enumerable.Range(0, VeeamReader.MaxItems + 5).Select(i => new BackupItemReport($"{i}", "x") { LastAt = Now.AddMinutes(-i) })] }));
            Assert.Equal((1, VeeamReader.MaxItems, "0"), (Read().Problems.Count, Read().Backups!.Items.Count, Read().Backups!.Items[0].Id));
            File.Delete(path); // most machines have none
            Assert.Equal((0, null), (Read().Problems.Count, Read().Backups));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // ---- Nexus ----

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private async Task ReportAsync(string credential, BackupServerReport? backups, params string[] problems)
    {
        await QueryAsync(db => db.Agents.ExecuteUpdateAsync(a => a.SetProperty(x => x.LastReportAt, (DateTimeOffset?)null), Ct));
        using var request = new HttpRequestMessage(HttpMethod.Post, AgentProtocol.ReportPath) { Content = JsonContent.Create(new AgentReport { Host = new() { Name = "server-1", SerialNumber = "SN-1" }, Backups = backups, Problems = [.. problems] }, ProtocolJson.Default.AgentReport) };
        request.Headers.Authorization = new("Bearer", credential);
        Assert.Equal(HttpStatusCode.OK, (await _app.Browser().SendAsync(request, Ct)).StatusCode);
    }

    private async Task<List<string>> AlertsAsync(DateTimeOffset at)
    {
        await _app.Services.GetRequiredService<WatchForProblems>().CheckAsync(at, Ct);
        return await QueryAsync(db => db.Alerts.Where(a => a.OpenedAt != null && (a.Kind == AlertKind.BackupServer || a.Kind == AlertKind.OldBackup)).OrderBy(a => a.Title).Select(a => a.Title).ToListAsync(Ct));
    }

    [Fact]
    public async Task What_an_agent_read_is_shown_with_the_other_backups_and_stays_when_reading_fails()
    {
        await _app.ReadyAsync();
        var (credential, source) = (AgentSecret.Create(), new Source { Name = "server-1", Kind = SourceKind.Agent, Enabled = true });
        await QueryAsync(db =>
        {
            db.Sources.Add(source);
            db.Agents.Add(new() { SourceId = source.Id, CredentialHash = AgentSecret.Hash(credential), LastContactAt = Now });
            return db.SaveChangesAsync(Ct);
        });
        var viewer = await _app.SignedInAsync(Role.Viewer);
        await ReportAsync(credential, null);
        Assert.Contains("No backup server yet", await viewer.GetStringAsync("/backups", Ct)); // an agent alone is none

        var readAt = Now.AddDays(-2);
        var report = new BackupServerReport("Veeam Backup & Replication")
        {
            Version = "13.0.0.1", ReadAt = readAt, Stores = [new("s", "Main repository") { SizeBytes = 1000, FreeBytes = 20, IsOnline = true }],
            Jobs = [new("j", "Nightly") { What = "VMware Backup", Result = BackupResult.Failed, LastRunAt = readAt }],
            Items = [new("a", "web") { LastAt = readAt.AddDays(-7), Count = 3 }, new("b", "mail") { LastAt = readAt.AddDays(-9), Count = 1 }, new("c", "files") { LastAt = readAt, Count = 1, IsDamaged = true }],
        };
        await ReportAsync(credential, report);
        // It is nine days ago for web, but only seven when Veeam was read.
        string[] all = ["A backup of files on server-1 is not good", "The backups on server-1 can't be read", "The job Nightly on server-1 failed", "There is no recent backup of mail", "The store Main repository on server-1 is nearly full"];
        Assert.Equal(all, await AlertsAsync(Now));

        // Nothing is known now, and that solves nothing.
        await ReportAsync(credential, new("Veeam Backup & Replication"), "Veeam could not be read: Access is denied.");
        Assert.Equal(all, await AlertsAsync(Now.AddMinutes(20)));
        foreach (var (url, text) in new[] { ("/backups", "mail"), ("/backups", "Not up to date: server-1"), ("/backups?view=jobs", "Nightly"), ("/backups?view=stores", "Main repository") })
            Assert.Contains(text, await viewer.GetStringAsync(url, Ct));
        var device = await QueryAsync(db => db.Devices.Select(d => d.Id).SingleAsync(Ct)); // the server is the machine of the agent, and not another device
        Assert.Contains("Veeam Backup &amp; Replication 13.0.0.1", await viewer.GetStringAsync($"/devices/{device}", Ct));

        await ReportAsync(credential, report with { ReadAt = DateTimeOffset.UtcNow });
        Assert.DoesNotContain("The backups on server-1 can't be read", await AlertsAsync(Now.AddMinutes(40)));

        await ReportAsync(credential, null); // no longer read there
        Assert.Contains("No backup server yet", await viewer.GetStringAsync("/backups", Ct));
    }

    [Fact]
    public void What_an_agent_says_about_backups_is_cleaned()
    {
        var facts = ReportFromAgent.Understand(new()
        {
            Host = new() { Name = "x" },
            Backups = new("Veeam\u0007") { ReadAt = Now.AddYears(5), Stores = [new("s", "\n") { SizeBytes = -5, FreeBytes = 9 }, null!], Jobs = [new("", "no id")], Items = [new("a", new string('x', 5000)) { LastAt = Now.AddYears(5), Count = -1 }, new("a", "again")] },
        }, []).Devices.Single().BackupServer!;
        Assert.True(facts.ReadAt <= DateTimeOffset.UtcNow);
        Assert.Equal(("Veeam", 0, "Without a name", null, null), (facts.Product, facts.Jobs.Count, facts.Stores.Single().Space.Name, facts.Stores.Single().Space.SizeBytes, facts.Stores.Single().Space.FreeBytes));
        var item = Assert.Single(facts.Items);
        Assert.Equal((null, 0), (item.LastAt, item.Count));
        Assert.True(item.Name.Length < 1000);
    }
}
