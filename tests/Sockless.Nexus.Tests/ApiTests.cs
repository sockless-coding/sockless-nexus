using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Features.Api;

namespace Sockless.Nexus.Tests;

public sealed class ApiTests(PostgresFixture postgres) : IAsyncDisposable
{
    private readonly NexusApp _app = new(postgres.NewDatabase());
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public ValueTask DisposeAsync() => _app.DisposeAsync();

    private async Task<T> QueryAsync<T>(Func<NexusDbContext, Task<T>> query)
    {
        await using var scope = _app.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<NexusDbContext>());
    }

    [Fact]
    public async Task A_program_reads_devices_with_its_token_and_nothing_else()
    {
        var admin = await _app.SignedInAsync(Role.Admin);
        Device Made(string name, string mac, string ip, DeviceStatus status = DeviceStatus.Active)
        {
            var device = new Device { Entered = { Name = name }, Status = status };
            device.Interfaces.Add(new() { DeviceId = device.Id, Name = "eth0", Mac = PhysicalAddress.Parse(mac) });
            device.Interfaces[0].Addresses.Add(new() { InterfaceId = device.Interfaces[0].Id, Ip = IPAddress.Parse(ip) });
            return device;
        }
        await QueryAsync(db => { db.Devices.AddRange(Made("web", "00005E005301", "192.0.2.10"), Made("db", "00005E005302", "192.0.2.11"), Made("old", "00005E005303", "192.0.2.10", DeviceStatus.Retired)); return db.SaveChangesAsync(Ct); });

        Assert.Contains("Enter the name", await (await admin.SubmitAsync("/users/programs", [])).TextAsync());
        var secret = Regex.Match(await (await admin.SubmitAsync("/users/programs", new() { ["name"] = "Gate" })).TextAsync(), "data-copy=\"new-token\"[\\s\\S]*<pre id=\"new-token\">([0-9a-f]{64})</pre>").Groups[1].Value;
        Assert.DoesNotContain(secret, await admin.GetStringAsync("/users/programs", Ct));
        Assert.NotEqual(secret, (await QueryAsync(db => db.ApiTokens.SingleAsync(Ct))).Hash);

        var program = _app.Browser();
        async Task<HttpStatusCode> StatusAsync(string url) => (await program.GetAsync(url, Ct)).StatusCode;
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync("/api/v1/devices"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await admin.GetAsync("/api/v1/devices", Ct)).StatusCode); // a session is not a token
        program.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", new string('0', 64));
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync("/api/v1/devices"));

        program.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", secret);
        async Task<string> NamesAsync(string query) => string.Join(" ", (await program.GetFromJsonAsync<ApiDevice[]>("/api/v1/devices" + query, Ct))!.Select(d => d.Name));
        Assert.Equal("db web", await NamesAsync(""));
        Assert.Equal("web", await NamesAsync("?ip=192.0.2.10"));
        Assert.Equal("db", await NamesAsync("?mac=00-00-5E-00-53-02"));
        Assert.Equal("", await NamesAsync("?ip=192.0.2.99"));
        Assert.Equal(HttpStatusCode.BadRequest, await StatusAsync("/api/v1/devices?ip=nonsense"));
        Assert.NotNull((await QueryAsync(db => db.ApiTokens.AsNoTracking().SingleAsync(Ct))).LastUsedAt);

        Assert.Equal("/sign-in", (await program.GetAsync("/devices", Ct)).Headers.Location?.AbsolutePath); // it opens no page
        Assert.Equal("/sign-in", (await program.PostAsync("/api/v1/devices", null, Ct)).Headers.Location?.AbsolutePath);

        var id = (await QueryAsync(db => db.ApiTokens.SingleAsync(Ct))).Id;
        var @operator = await _app.SignedInAsync(Role.Operator);
        Assert.Equal("/access-denied", (await @operator.GetAsync("/users/programs", Ct)).Headers.Location?.AbsolutePath);
        await admin.SubmitAsync("/users/programs", new() { ["id"] = id.ToString() }, "?handler=Delete");
        Assert.Equal(HttpStatusCode.Unauthorized, await StatusAsync("/api/v1/devices"));
    }
}
