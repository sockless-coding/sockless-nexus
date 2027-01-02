using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.RazorPages.Infrastructure;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.StaticAssets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Tests;

/// <summary>Runs the real app against PostgreSQL. Every test has its own app and database.</summary>
public sealed class AppTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    // ---- Authorization ----

    [Theory]
    [InlineData("/css/site.css")]
    [InlineData("/icons.svg")]
    [InlineData("/fonts/raleway-variable.woff2")]
    public async Task Browsers_may_keep_static_files_while_signed_in(string path)
    {
        var browser = await _app.SignedInAsync(Role.Viewer);
        var response = await browser.GetAsync(path, Ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(response.Headers.CacheControl?.NoStore);
        Assert.False(response.Headers.Contains("Set-Cookie"));
        Assert.True(response.Headers.Contains("Content-Security-Policy"));
    }

    [Fact]
    public async Task Htmx_keeps_no_page_content_in_the_browser()
    {
        var html = await (await _app.SignedInAsync(Role.Viewer)).GetStringAsync("/overview", Ct);
        var config = html.Split("<meta name=\"htmx-config\" content='")[1].Split('\'')[0];
        Assert.Equal(0, JsonDocument.Parse(config).RootElement.GetProperty("historyCacheSize").GetInt32());
        Assert.False(JsonDocument.Parse(config).RootElement.GetProperty("allowEval").GetBoolean());
    }

    [Fact]
    public async Task Only_the_listed_endpoints_are_anonymous()
    {
        await _app.ReadyAsync();
        var loader = _app.Services.GetRequiredService<PageLoader>();
        var open = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in _app.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>())
        {
            // Static files are public: the sign-in page needs its styles, fonts and icons.
            if (endpoint.Metadata.GetMetadata<StaticAssetDescriptor>() is not null)
                continue;

            // Pages are compiled on first use, and only then carry the attributes of their page model.
            var anonymous = endpoint.Metadata.GetMetadata<PageActionDescriptor>() is { } page
                ? (await loader.LoadAsync(page, endpoint.Metadata)).EndpointMetadata!.OfType<IAllowAnonymous>().Any()
                : endpoint.Metadata.GetMetadata<IAllowAnonymous>() is not null;
            if (anonymous)
                open.Add(endpoint.RoutePattern.RawText!.TrimStart('/'));
        }

        Assert.Equal(["api/agents/enrol", "api/agents/report", "api/agents/update", "api/agents/update/{file}", "api/agents/work", "api/agents/work/progress", "api/v1/devices", "health", "setup", "sign-in", "sign-in/code", "sign-in/external"], open);
    }

    [Fact]
    public async Task Signed_out_visitors_are_sent_to_sign_in()
    {
        await _app.ReadyAsync();
        var browser = _app.Browser();
        foreach (var url in (string[])["/", "/overview", "/users", "/users/new", "/users/programs", "/audit", "/account/password", "/account/two-factor", "/access-denied",
            "/devices", "/devices/new", "/devices/types", "/devices/types/new", "/devices/import", "/devices/export", "/virtualization", "/ups", "/phases", "/backups", "/networks", "/networks/new", "/networks/vlan", "/locations", "/locations/new", "/racks", "/racks/new", "/maps", "/maps/new", "/topology", "/topology/weak-points", "/exposures", "/smart-home", "/smart-home/switching", "/zigbee", "/protection", "/changes", "/history", "/alerts", "/language-model", "/ask", "/reports", "/reports/new", "/reports/schedule", "/review", "/agents", "/software", "/software/updates", "/software/vulnerabilities", "/software/images", "/software/advisories", "/software/rules", "/software/rules/new", "/sources", "/sources/new/Proxmox", "/sources/new/UniFi", "/sources/new/Juniper", "/sources/new/Snmp", "/sources/new/TpLink", "/sources/new/Qnap", "/sources/new/Gate", "/sources/new/Port", "/sources/new/Zigbee2Mqtt", "/sources/new/Slzb", "/sources/new/SmartMeter", "/sources/new/Redfish", "/sources/new/IntelAmt", "/sources/new/ProxmoxBackup", "/sources/new/Veeam"])
        {
            var response = await browser.GetAsync(url, Ct);
            Assert.Equal((url, "/sign-in"), (url, response.Headers.Location?.AbsolutePath));
        }
    }

    [Fact]
    public async Task Roles_limit_pages_and_posts()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var @operator = await _app.SignedInAsync(Role.Operator);
        var viewer = await _app.SignedInAsync(Role.Viewer);

        string[] everyone = ["/overview", "/devices", "/devices/export", "/virtualization", "/ups", "/phases", "/backups", "/networks", "/locations", "/racks", "/maps", "/topology", "/topology/weak-points", "/exposures", "/smart-home", "/zigbee", "/protection", "/changes", "/history", "/account/password", "/account/two-factor"];
        string[] operators = ["/devices/new", "/devices/import", "/networks/new", "/locations/new", "/racks/new", "/maps/new", "/ask", "/reports", "/reports/new", "/review", "/agents", "/software", "/software/updates", "/software/vulnerabilities", "/software/images", "/software/advisories", "/software/rules", "/sources"];
        string[] admins = ["/smart-home/switching", "/devices/types", "/devices/types/new", "/software/rules/new", "/sources/new/Proxmox", "/sources/new/UniFi", "/sources/new/Juniper", "/sources/new/Snmp", "/sources/new/TpLink", "/sources/new/Qnap", "/sources/new/Gate", "/sources/new/Port", "/sources/new/Zigbee2Mqtt", "/sources/new/Slzb", "/sources/new/SmartMeter", "/sources/new/Redfish", "/sources/new/IntelAmt", "/sources/new/ProxmoxBackup", "/sources/new/Veeam", "/users", "/users/new", "/users/programs", "/audit", "/alerts", "/reports/schedule", "/language-model"];

        await ExpectAsync(viewer, everyone, [.. operators, .. admins]);
        await ExpectAsync(@operator, [.. everyone, .. operators], admins);
        await ExpectAsync(admin, [.. everyone, .. operators, .. admins], []);

        // Links a role can't use are not shown either.
        Assert.DoesNotContain("/users", await viewer.GetStringAsync("/overview", Ct));
        Assert.Contains("/users", await admin.GetStringAsync("/overview", Ct));

        static async Task ExpectAsync(HttpClient browser, string[] allowed, string[] denied)
        {
            foreach (var url in allowed)
                Assert.Equal((url, HttpStatusCode.OK), (url, (await browser.GetAsync(url, Ct)).StatusCode));
            foreach (var url in denied)
            {
                Assert.Equal((url, "/access-denied"), (url, (await browser.GetAsync(url, Ct)).Headers.Location?.AbsolutePath));
                Assert.Equal((url, "/access-denied"), (url, (await browser.PostAsync(url, null, Ct)).Headers.Location?.AbsolutePath));
            }
        }
    }

    [Fact]
    public async Task Posts_without_an_antiforgery_token_are_refused()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        var response = await admin.PostAsync("/users/new", new FormUrlEncodedContent(new Dictionary<string, string> { ["Input.UserName"] = "eve", ["Input.Password"] = NexusApp.Password }), Ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Until_the_database_is_up_pages_and_the_health_check_say_so()
    {
        await using var app = new NexusApp("Host=127.0.0.1;Port=9;Database=nexus;Username=nexus;Password=none;Timeout=1");
        var page = await app.Browser().GetAsync("/sign-in", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, page.StatusCode);
        Assert.Contains("waiting for its database", await page.TextAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await app.Browser().GetAsync("/health", Ct)).StatusCode);
        await _app.ReadyAsync();
        Assert.Equal(HttpStatusCode.OK, (await _app.Browser().GetAsync("/health", Ct)).StatusCode);
    }

    // ---- Accounts ----

    [Fact]
    public async Task Setup_creates_one_admin_and_then_disappears()
    {
        await _app.ReadyAsync();
        var browser = _app.Browser();
        Assert.Equal("/setup", (await browser.GetAsync("/sign-in", Ct)).Headers.Location?.ToString());

        Dictionary<string, string> fields = new() { ["Input.Code"] = "wrong", ["Input.UserName"] = "first", ["Input.Password"] = NexusApp.Password };
        Assert.Contains("does not match", await (await browser.SubmitAsync("/setup", fields)).TextAsync());

        fields["Input.Code"] = NexusApp.SetupCode;
        Assert.Equal("/overview", (await browser.SubmitAsync("/setup", fields)).Headers.Location?.ToString());
        Assert.Equal(HttpStatusCode.OK, (await browser.GetAsync("/users", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await _app.Browser().GetAsync("/setup", Ct)).StatusCode);
    }

    [Fact]
    public async Task The_sign_out_button_works()
    {
        var viewer = await _app.SignedInAsync(Role.Viewer);
        var html = await viewer.GetStringAsync("/overview", Ct);
        var form = html[html.IndexOf("action=\"/sign-out\"", StringComparison.Ordinal)..];
        var token = System.Text.RegularExpressions.Regex.Match(form[..form.IndexOf("</form>", StringComparison.Ordinal)], "__RequestVerificationToken\" type=\"hidden\" value=\"([^\"]+)").Groups[1].Value;

        var response = await viewer.PostAsync("/sign-out", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = token }), Ct);
        Assert.Equal("/sign-in", response.Headers.Location?.ToString());
        Assert.Equal("/sign-in", (await viewer.GetAsync("/overview", Ct)).Headers.Location?.AbsolutePath);
    }

    [Fact]
    public async Task Accounts_lock_after_repeated_failures()
    {
        await _app.SignedInAsync(Role.Admin, "target");
        var browser = _app.Browser();
        for (var i = 0; i < 5; i++)
            await browser.SubmitAsync("/sign-in", new() { ["Input.UserName"] = "target", ["Input.Password"] = "wrong" });

        var response = await browser.SubmitAsync("/sign-in", new() { ["Input.UserName"] = "target", ["Input.Password"] = NexusApp.Password });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains("locked", await response.TextAsync());
    }

    [Fact]
    public async Task The_last_admin_stays_and_disabling_ends_sessions()
    {
        var admin = await _app.SignedInAsync(Role.Admin, "boss");
        var @operator = await _app.SignedInAsync(Role.Operator, "helper");
        var ids = await QueryAsync(db => db.Users.ToDictionaryAsync(u => u.UserName!, u => u.Id, Ct));

        var demote = await admin.SubmitAsync($"/users/{ids["boss"]}", new() { ["Input.UserName"] = "boss", ["Input.Role"] = "Viewer", ["Input.Enabled"] = "true" });
        Assert.Contains("last active Admin", await demote.TextAsync());

        var disable = await admin.SubmitAsync($"/users/{ids["helper"]}", new() { ["Input.UserName"] = "helper", ["Input.Role"] = "Operator", ["Input.Enabled"] = "false" });
        Assert.Equal(HttpStatusCode.Redirect, disable.StatusCode);
        Assert.Equal("/sign-in", (await @operator.GetAsync("/overview", Ct)).Headers.Location?.AbsolutePath);

        var again = await _app.Browser().SubmitAsync("/sign-in", new() { ["Input.UserName"] = "helper", ["Input.Password"] = NexusApp.Password });
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
    }
}
