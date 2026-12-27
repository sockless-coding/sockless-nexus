using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.Proxmox;

/// <summary>
/// Starts, shuts down, names and tags virtual machines and containers, with a token of its own. Fields and rights were checked
/// against the API description and source of Proxmox VE in December 2026.
/// </summary>
public sealed partial class ProxmoxChanger : IChanger
{
    private const string Versions = "9.";
    private const int ShutdownSeconds = 180;

    public SourceKind Kind => SourceKind.Proxmox;
    public string[] Steps =>
    [
        "Make a second API token for the user of Nexus, with privilege separation. The first one keeps only its rights to read.",
        "Make a role with VM.Audit, VM.PowerMgmt, VM.Config.Options and VM.Config.Network. The last one is needed to rename containers; leave it out if you don't.",
        "Give the token that role on /vms, or only on the machines or the pool that Nexus may change. Its user needs the same rights.",
        "Enter the token here under Edit, as token for changes.",
        "Changes are only made on Proxmox VE 9.",
    ];
    public string Safety => "Nexus reads the machine again. When something isn't right, it puts the old setting back. A machine that doesn't shut down in time stays on: Nexus never pulls the plug.";
    public TimeSpan Settles => TimeSpan.FromSeconds(ShutdownSeconds + 60);

    public bool Can(ChangeRequest request) => request is GuestChange;

    private sealed record Guest(string Path, string Node, string Type, JsonElement Config, JsonElement Status);

    public async Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        using var http = Open(connection);
        return Plan(await FindAsync(http, request.Key!, ct), (GuestChange)request);
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        using var http = Open(connection);
        Guest guest;
        try
        {
            guest = await FindAsync(http, request.Key!, ct);
        }
        catch (SourceException e) when (e is not ChangeRefusedException)
        {
            throw new ChangeRefusedException(e.Message, e); // so far it was only read
        }
        if (!Plan(guest, (GuestChange)request).IsSameAs(plan.Values))
            throw new ChangeRefusedException("It is no longer as the preview showed.");
        return new Applied(await MakeAsync(http, guest, (GuestChange)request, ct), async token =>
        {
            using var again = Open(connection);
            var (left, undo) = (await FindAsync(again, request.Key!, token), (GuestChange)plan.Undo!);
            if (!Plan(left, undo).IsDone && await MakeAsync(again, left, undo, token) is { } problem)
                throw new SourceException(problem);
        });
    }

    private static PinnedHttp Open(SourceConnection connection)
    {
        if (connection[ProxmoxCollector.ChangeToken] == "")
            throw new ChangeRefusedException("There is no token for changes yet. Make one in Proxmox, and enter it at this source.");
        var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", $"PVEAPIToken={connection[ProxmoxCollector.ChangeToken]}={connection[ProxmoxCollector.ChangeSecret]}");
        return http;
    }

    private static async Task<JsonElement> GetAsync(PinnedHttp http, string path, CancellationToken ct) =>
        (await http.GetAsync("api2/json" + path, ct)).Field("data") ?? throw new SourceException($"The answer for {path} has no data.");

    /// <summary>By the key of the inventory, which has more in it than the number. Proxmox gives numbers out again.</summary>
    private static async Task<Guest> FindAsync(PinnedHttp http, string key, CancellationToken ct)
    {
        var release = (await GetAsync(http, "/version", ct)).Text("release") ?? "";
        if (!release.StartsWith(Versions, StringComparison.Ordinal))
            throw new ChangeRefusedException($"Changes were never tested on Proxmox VE {release}, so Nexus doesn't make any there. Reading still works.");
        if (key.Split('/') is not [("qemu" or "lxc") and var type, var id, _])
            throw new ChangeRefusedException("This is not a machine that Nexus can change.");
        if ((await GetAsync(http, "/cluster/resources", ct)).Items().FirstOrDefault(r => r.Text("type") == type && r.Text("vmid") == id && !r.Flag("template")).Text("node") is not { } node)
            throw new ChangeRefusedException("The token for changes doesn't see this machine. Is it still there, and does the token have VM.Audit?");
        var path = $"/nodes/{Uri.EscapeDataString(node)}/{type}/{Uri.EscapeDataString(id)}";
        var config = await GetAsync(http, path + "/config", ct);
        if (ProxmoxCollector.Key(type, id, config) != key)
            throw new ChangeRefusedException("Another machine has this number now.");
        return new(path, node, type, config, await GetAsync(http, path + "/status/current", ct));
    }

    private static ChangePlan Plan(Guest guest, GuestChange change)
    {
        if ((guest.Status.Text("lock") ?? guest.Config.Text("lock")) is { } locked)
            throw new ChangeRefusedException($"Proxmox is busy with this machine ({locked}). Try again later.");
        switch (change)
        {
            case SetGuestPower power:
                if (guest.Status.Field("ha")?.Flag("managed") == true)
                    throw new ChangeRefusedException("High availability starts and stops this machine. Change it there.");
                var isRunning = guest.Status.Text("status") switch { "running" => true, "stopped" => false, var other => throw new ChangeRefusedException($"Its state is \"{other}\".") };
                return new([new("Power", Show(isRunning), Show(power.Running))], power with { Running = isRunning },
                    power.Running ? [] : [$"It is asked to shut down, as with the button on a computer. If it is still on after {ShutdownSeconds / 60} minutes, it stays on."]);
            case SetGuestName name:
                if (name.Name is { } text && (text.Length > 253 || !HostName().IsMatch(text)))
                    throw new ChangeRefusedException("The name may only have letters, digits, hyphens and dots.");
                if (name.Name is null && guest.Type == "lxc")
                    throw new ChangeRefusedException("A container needs a name.");
                var old = guest.Config.Text(NameField(guest));
                return new([new("Name", old, name.Name)], name with { Name = old }, guest.Type == "lxc" ? ["A running container uses its new name after it is started again."] : ["This is the name in Proxmox. The system inside of the machine keeps its own."]);
            case SetGuestTags tags:
                if (tags.Tags.Any(t => !Tag().IsMatch(t)) || tags.Tags.Length > 50)
                    throw new ChangeRefusedException("A tag may have small letters, digits, and - _ + . after the first character.");
                var now = ProxmoxCollector.Tags(guest.Config.Text("tags"));
                return new([new("Tags", Join(now), Join(tags.Tags))], tags with { Tags = [.. now] }, []);
            default:
                throw new System.Diagnostics.UnreachableException();
        }

        static string Show(bool running) => running ? "On" : "Off";
        static string? Join(IEnumerable<string> tags) => string.Join(", ", tags.Distinct().Order(StringComparer.Ordinal)).OrNull();
    }

    private static string NameField(Guest guest) => guest.Type == "lxc" ? "hostname" : "name";

    /// <returns>What went wrong on their side, or null.</returns>
    private static async Task<string?> MakeAsync(PinnedHttp http, Guest guest, GuestChange change, CancellationToken ct)
    {
        switch (change)
        {
            case SetGuestPower { Running: true }:
                return await RunAsync("/status/start", []);
            case SetGuestPower:
                return await RunAsync("/status/shutdown", new() { ["timeout"] = $"{ShutdownSeconds}" });
            case SetGuestName name:
                await SetAsync(NameField(guest), name.Name);
                return null;
            case SetGuestTags tags:
                await SetAsync("tags", string.Join(';', tags.Tags).OrNull());
                return null;
            default:
                throw new System.Diagnostics.UnreachableException();
        }

        // With the digest, Proxmox refuses it when someone else changed the machine in the meantime.
        Task SetAsync(string field, string? value) => SendAsync(HttpMethod.Put, "/config", new() { [value is null ? "delete" : field] = value ?? field, ["digest"] = guest.Config.Text("digest") ?? throw new ChangeRefusedException("Proxmox doesn't give the digest of the configuration.") });

        async Task<string?> RunAsync(string path, Dictionary<string, string> values)
        {
            var task = (await SendAsync(HttpMethod.Post, path, values)).Text("data") ?? throw new SourceException("Proxmox didn't say which task it started.");
            while (true)
            {
                var status = await GetAsync(http, $"/nodes/{Uri.EscapeDataString(guest.Node)}/tasks/{Uri.EscapeDataString(task)}/status", ct);
                if (status.Text("status") == "stopped")
                    return status.Text("exitstatus") is var exit && (exit == "OK" || exit?.StartsWith("WARNINGS", StringComparison.Ordinal) == true) ? null : $"Proxmox says: {exit}.";
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
            }
        }

        async Task<JsonElement> SendAsync(HttpMethod method, string path, Dictionary<string, string> values)
        {
            using var message = new HttpRequestMessage(method, "api2/json" + guest.Path + path) { Content = new FormUrlEncodedContent(values) };
            try
            {
                return await http.SendAsync(message, ct);
            }
            catch (HttpStatusException e) when ((int)e.Status is >= 400 and < 500 && e.Status != HttpStatusCode.RequestTimeout)
            {
                throw new ChangeRefusedException(e.Status == HttpStatusCode.Forbidden ? "The token for changes doesn't have the right to do this. See the steps at this source." : $"Proxmox refused it ({(int)e.Status}).", e);
            }
        }
    }

    private sealed class Applied(string? problem, Func<CancellationToken, Task> undo) : IAppliedChange
    {
        public string? Problem => problem;
        public Task KeepAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UndoAsync(CancellationToken ct) => undo(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [GeneratedRegex(@"^(?!-)[A-Za-z0-9-]{1,63}(?<!-)(\.(?!-)[A-Za-z0-9-]{1,63}(?<!-))*\z")]
    private static partial Regex HostName();

    [GeneratedRegex(@"^[a-z0-9_][a-z0-9_\-+.]{0,99}\z")]
    private static partial Regex Tag();
}
