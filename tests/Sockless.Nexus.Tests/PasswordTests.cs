using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Tests;

/// <summary>The dialog that asks for the password again, and how long an answer counts.</summary>
public sealed class PasswordTests : IAsyncDisposable
{
    private const string Dialog = "<dialog", Allow = "?handler=AllowChanges", TwoFactor = "/account/two-factor";

    private readonly ShiftedTime _time = new();
    private readonly NexusApp _app;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public PasswordTests(PostgresFixture postgres) => _app = new(postgres.NewDatabase(), services: s => s.AddSingleton<TimeProvider>(_time));

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    private static Dictionary<string, string> Password(string password = NexusApp.Password) => new() { ["password"] = password };

    /// <summary>An Admin with two-factor sign-in. Turning that on ends what was entered before.</summary>
    private async Task<HttpClient> AdminAsync(string? name = null)
    {
        var admin = await _app.SignedInAsync(Role.Admin, name);
        await TwoFactorTests.TurnOnAsync(admin);
        return admin;
    }

    private async Task<string> SourceAsync(string name)
    {
        await _app.ReadyAsync();
        var source = new Source { Name = name, Kind = SourceKind.Juniper, Address = "ssh://192.0.2.2:830/", Enabled = true, NextRunAt = DateTimeOffset.UtcNow.AddDays(1) };
        await QueryAsync(db => { db.Sources.Add(source); return db.SaveChangesAsync(Ct); });
        return $"/sources/{source.Id}";
    }

    private Task<string[]> AllowedAsync() => QueryAsync(db => db.Sources.Where(s => s.ChangesEnabled).OrderBy(s => s.Name).Select(s => s.Name).ToArrayAsync(Ct));

    [Fact]
    public async Task It_is_asked_once_for_several_devices_and_again_after_a_while()
    {
        string[] sources = [await SourceAsync("a"), await SourceAsync("b"), await SourceAsync("c")];
        var admin = await AdminAsync();
        Assert.DoesNotContain("type=\"password\"", await admin.GetStringAsync(sources[0], Ct));

        // More often than wrong passwords are allowed: being asked is not a failed attempt.
        for (var i = 0; i < 6; i++)
        {
            var asked = await (await admin.SubmitAsync(sources[0], [], Allow)).TextAsync();
            Assert.Contains(Dialog, asked);
            Assert.Contains("Allow changes on a", asked);
            Assert.Contains($"action=\"{sources[0]}{Allow}\"", asked);
            Assert.DoesNotContain("password is wrong", asked);
        }
        Assert.Empty(await AllowedAsync());

        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(sources[0], Password(), Allow)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await admin.SubmitAsync(sources[1], [], Allow)).StatusCode);
        Assert.Equal(["a", "b"], await AllowedAsync());

        _time.Offset = PasswordCheck.Grace + TimeSpan.FromMinutes(1);
        Assert.Contains(Dialog, await (await admin.SubmitAsync(sources[2], [], Allow)).TextAsync());
        Assert.Equal(["a", "b"], await AllowedAsync());
    }

    [Fact]
    public async Task Using_it_does_not_make_it_last_longer()
    {
        string[] sources = [await SourceAsync("a"), await SourceAsync("b"), await SourceAsync("c")];
        var admin = await AdminAsync();
        await admin.SubmitAsync(sources[0], Password(), Allow);
        _time.Offset = TimeSpan.FromMinutes(20);
        await admin.SubmitAsync(sources[1], [], Allow);
        _time.Offset = TimeSpan.FromMinutes(40);
        await admin.SubmitAsync(sources[2], [], Allow);
        Assert.Equal(["a", "b"], await AllowedAsync());
    }

    [Fact]
    public async Task Signing_in_counts_only_after_the_second_step_and_until_signing_out()
    {
        string[] sources = [await SourceAsync("a"), await SourceAsync("b")];
        await _app.SignedInAsync(Role.Admin, "other");
        var (_, codes) = await TwoFactorTests.TurnOnAsync(await _app.SignedInAsync(Role.Admin, "anna"));

        var browser = _app.Browser();
        var first = await browser.SubmitAsync("/sign-in", new() { ["Input.UserName"] = "anna", ["Input.Password"] = NexusApp.Password });
        Assert.DoesNotContain(first.Headers.GetValues("Set-Cookie"), c => c.StartsWith("sockless-nexus-confirmed="));
        var second = await browser.SubmitAsync("/sign-in/code", new() { ["Input.Code"] = codes[0] });
        var confirmed = Assert.Single(second.Headers.GetValues("Set-Cookie"), c => c.StartsWith("sockless-nexus-confirmed="));
        foreach (var part in new[] { "httponly", "secure", "samesite=strict", "max-age=1800" })
            Assert.Contains(part, confirmed);
        Assert.Equal(HttpStatusCode.Redirect, (await browser.SubmitAsync(sources[0], [], Allow)).StatusCode);

        // It says nothing about another user, or after signing out.
        var copy = confirmed.Split(';')[0];
        var other = await AdminAsync("kim");
        other.DefaultRequestHeaders.Add("Cookie", copy);
        Assert.Contains(Dialog, await (await other.SubmitAsync(sources[1], [], Allow)).TextAsync());
        var left = await browser.SubmitAsync("/overview", [], "/../sign-out");
        Assert.Contains(left.Headers.GetValues("Set-Cookie"), c => c.StartsWith("sockless-nexus-confirmed=;"));
        Assert.Equal(["a"], await AllowedAsync());
    }

    [Fact]
    public async Task Two_factor_sign_in_always_asks()
    {
        var browser = await _app.SignedInAsync(Role.Viewer); // has just entered it
        Assert.Contains("asked every time", await (await browser.SubmitAsync(TwoFactor, [], "?handler=Start")).TextAsync());
        await TwoFactorTests.TurnOnAsync(browser);
        await browser.SubmitAsync(TwoFactor, Password(), "?handler=Codes");
        foreach (var handler in new[] { "Codes", "Off" })
            Assert.Contains("asked every time", await (await browser.SubmitAsync(TwoFactor, [], $"?handler={handler}")).TextAsync());
        Assert.True(await QueryAsync(db => db.Users.Select(u => u.TwoFactorEnabled).SingleAsync(Ct)));
    }
}
