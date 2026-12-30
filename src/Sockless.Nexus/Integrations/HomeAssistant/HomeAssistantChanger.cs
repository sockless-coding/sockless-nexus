using System.Net.Http.Json;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.HomeAssistant;

/// <summary>
/// Turns lights and switches on and off, and nothing else. See https://developers.home-assistant.io/docs/api/rest/ and
/// components/api/__init__.py of Home Assistant 2026.12.
/// </summary>
/// <param name="patience">How long a device gets to say that it switched.</param>
public sealed class HomeAssistantChanger(TimeSpan? patience = null) : IChanger
{
    /// <summary>The first version that this was checked against. There is one every month, and what it did is read back each time.</summary>
    private static readonly Version Oldest = new(2026, 12);

    private readonly TimeSpan _patience = patience ?? TimeSpan.FromSeconds(8);

    public SourceKind Kind => SourceKind.HomeAssistant;
    public string[] Steps =>
    [
        "Nothing more to set up: the token can already switch everything that Home Assistant controls. It can't be limited there.",
        "Nexus only turns lights and switches on and off, and only those that an Admin chose under Smart home > Switching.",
        "Operators can switch them too, with one press and without a password. Those that an Admin marked as important need a preview and an Admin.",
        "Home Assistant has to be 2026.12 or newer.",
    ];
    public string Safety => "Home Assistant can't take a change back by itself. When a device doesn't say that it switched, Nexus switches it back.";
    public TimeSpan Settles => TimeSpan.FromSeconds(30);

    public bool Can(ChangeRequest request) => request is SwitchPower change && HomeAssistantSwitches.IsSwitch(change.Entity);

    public async Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        var change = Checked(request);
        using var http = Open(connection);
        var config = await http.GetAsync("api/config", ct);
        if (!Version.TryParse(string.Join('.', (config.Text("version") ?? "").Split('.').Take(2)), out var version) || version < Oldest)
            throw new ChangeRefusedException($"Nexus only switches through Home Assistant {Oldest.Major}.{Oldest.Minor} or newer.");
        using (var socket = await HomeAssistantSocket.OpenAsync(http, connection["token"], ct))
            if ((await socket.EntitiesAsync(ct))?.Items("entities").Any(e => e.Text("ei") == change.Entity && e.Text("di") == change.HomeDevice) != true)
                throw new ChangeRefusedException($"{change.Entity} is no longer the same device in Home Assistant. Choose it again under Smart home > Switching.");
        var isOn = await IsOnAsync(http, change, ct) ?? throw new ChangeRefusedException("Home Assistant can't reach it now.");
        return new([new("Power", Word(isOn), Word(change.On))], change with { On = isOn }, []);
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        var change = Checked(request);
        ChangePlan now;
        try
        {
            now = await PlanAsync(connection, request, ct);
        }
        catch (SourceException e) when (e is not ChangeRefusedException)
        {
            throw new ChangeRefusedException(e.Message, e); // so far it was only read
        }
        if (!now.IsSameAs(plan.Values))
            throw new ChangeRefusedException("It is no longer as it was a moment ago.");
        using var http = Open(connection);
        return new Applied(this, connection, (SwitchPower)plan.Undo!, await SwitchAsync(http, change, ct) ? null : "Home Assistant passed it on, but the device doesn't say that it switched.");
    }

    /// <returns>Whether the device says that it did.</returns>
    private async Task<bool> SwitchAsync(PinnedHttp http, SwitchPower change, CancellationToken ct)
    {
        using (var message = new HttpRequestMessage(HttpMethod.Post, $"api/services/{change.Entity.Split('.')[0]}/turn_{(change.On ? "on" : "off")}") { Content = JsonContent.Create(new { entity_id = change.Entity }) })
            try
            {
                await http.SendAsync(message, ct);
            }
            catch (HttpStatusException e) when ((int)e.Status is >= 400 and < 500)
            {
                throw new ChangeRefusedException($"Home Assistant doesn't do it. {e.Message}", e);
            }
        // It answers when it has passed it on. What the device says comes a moment later.
        var until = DateTimeOffset.UtcNow + _patience;
        while (true)
        {
            if (await IsOnAsync(http, change, ct) == change.On)
                return true;
            if (DateTimeOffset.UtcNow >= until)
                return false;
            await Task.Delay(250, ct);
        }
    }

    /// <summary>Null when Home Assistant doesn't know, such as for one without power.</summary>
    private static async Task<bool?> IsOnAsync(PinnedHttp http, SwitchPower change, CancellationToken ct) =>
        (await http.GetAsync($"api/states/{change.Entity}", ct)).Text("state") switch { "on" => true, "off" => false, _ => null };

    private SwitchPower Checked(ChangeRequest request) => Can(request) ? (SwitchPower)request : throw new ChangeRefusedException("Nexus can't change this here.");
    private static string Word(bool isOn) => isOn ? "On" : "Off";

    private static PinnedHttp Open(SourceConnection connection)
    {
        var http = new PinnedHttp(connection.Address, connection.Pin);
        http.AddHeader("Authorization", $"Bearer {connection["token"]}");
        return http;
    }

    private sealed class Applied(HomeAssistantChanger changer, SourceConnection connection, SwitchPower undo, string? problem) : IAppliedChange
    {
        public string? Problem => problem;
        public Task KeepAsync(CancellationToken ct) => Task.CompletedTask;

        public async Task UndoAsync(CancellationToken ct)
        {
            using var http = Open(connection);
            await changer.SwitchAsync(http, undo, ct);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
