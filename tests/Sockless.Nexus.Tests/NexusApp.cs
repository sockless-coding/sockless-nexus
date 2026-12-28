using System.Net;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Testcontainers.PostgreSql;

[assembly: AssemblyFixture(typeof(Sockless.Nexus.Tests.PostgresFixture))]

namespace Sockless.Nexus.Tests;

/// <summary>One PostgreSQL container for the whole run. Each app gets its own database in it.</summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18").WithCommand("-c", "max_connections=500").Build();

    public async ValueTask InitializeAsync() => await _container.StartAsync();
    public ValueTask DisposeAsync() => _container.DisposeAsync();

    /// <summary>Connections are reused, or a run takes every port Windows has, and closed soon, because each database has a pool of its own.</summary>
    public string NewDatabase() =>
        new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = $"nexus_{Guid.NewGuid():N}", ConnectionIdleLifetime = 5, ConnectionPruningInterval = 1 }.ToString();
}

public sealed class NexusApp(string connectionString, Dictionary<string, string>? settings = null, Action<IServiceCollection>? services = null) : WebApplicationFactory<Program>
{
    public const string SetupCode = "test-setup-code-0001";
    public const string Password = "correct horse battery";

    private readonly string _files = Path.Combine(Path.GetTempPath(), $"nexus-tests-{Guid.NewGuid():N}");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureLogging(logging => logging.ClearProviders().AddConsole().SetMinimumLevel(LogLevel.Warning)); // not the Windows event log
        foreach (var (key, value) in new Dictionary<string, string>
        {
            ["ConnectionStrings:Nexus"] = connectionString,
            ["Nexus:SetupCode"] = SetupCode,
            ["Nexus:VulnerabilityFeeds"] = "false", // a test never asks the internet
            ["Nexus:KeysPath"] = Path.Combine(_files, "keys"),
        })
            builder.UseSetting(key, value);
        foreach (var (key, value) in settings ?? [])
            builder.UseSetting(key, value);
        if (services is not null)
            builder.ConfigureTestServices(services);
    }

    public HttpClient Browser() => CreateClient(new() { BaseAddress = new("https://localhost"), AllowAutoRedirect = false });

    public Task ReadyAsync() => Services.GetRequiredService<DatabaseStartup>().Ready.WaitAsync(TimeSpan.FromSeconds(60));

    /// <summary>A browser signed in as a new user with this role.</summary>
    public async Task<HttpClient> SignedInAsync(Role role, string? name = null)
    {
        await ReadyAsync();
        name ??= $"{role}-{Guid.NewGuid():N}".ToLowerInvariant();
        await using (var scope = Services.CreateAsyncScope())
        {
            var users = scope.ServiceProvider.GetRequiredService<UserManager<NexusUser>>();
            Assert.True((await users.CreateAsync(new NexusUser { UserName = name, Role = role }, Password)).Succeeded);
        }

        var browser = Browser();
        var response = await browser.SubmitAsync("/sign-in", new() { ["Input.UserName"] = name, ["Input.Password"] = Password });
        Assert.Equal("/overview", response.Headers.Location?.ToString());
        return browser;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && Directory.Exists(_files))
            Directory.Delete(_files, recursive: true);
    }
}

public static partial class BrowserExtensions
{
    /// <summary>Loads a page and submits a form to it, with the antiforgery token a browser would send.</summary>
    public static async Task<HttpResponseMessage> SubmitAsync(
        this HttpClient browser, string url, Dictionary<string, string> fields, string query = "")
    {
        var ct = TestContext.Current.CancellationToken;
        var html = await browser.GetStringAsync(url, ct);
        // A form with an address of its own only gets a token when it asks for one. In a browser it would fail.
        Assert.Equal(PostPattern().Count(html), TokenPattern().Count(html));
        fields = new(fields) { ["__RequestVerificationToken"] = TokenPattern().Match(html).Groups[1].Value };
        return await browser.PostAsync(url + query, new FormUrlEncodedContent(fields), ct);
    }

    public static async Task<string> TextAsync(this HttpResponseMessage response) =>
        WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

    [GeneratedRegex("""name="__RequestVerificationToken" type="hidden" value="([^"]+)""")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("<form[^>]*method=\"post\"")]
    private static partial Regex PostPattern();
}
