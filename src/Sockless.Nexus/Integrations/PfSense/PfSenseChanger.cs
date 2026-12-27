using System.Net;
using System.Net.Sockets;
using System.Text.Json;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Common.DeviceChange;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Integrations.PfSense;

/// <summary>DHCP reservations and the names in them, through pfSense's own functions. So its configuration history has an entry too.</summary>
/// <param name="versions">What the integration tests have run against. Nothing else is changed.</param>
public sealed class PfSenseChanger(string[] versions) : IChanger
{
    public PfSenseChanger() : this(["2.7.2-RELEASE"]) { }

    public SourceKind Kind => SourceKind.PfSense;
    public string[] Steps =>
    [
        "Nothing more to set up: the key that reads can already change everything.",
        $"Changes are only made on versions they were tested on: {string.Join(", ", versions)}.",
    ];
    public string Safety => "Nexus reads the setting back. When it isn't right, Nexus puts the old one back. The firewall keeps every change in its own configuration history too.";
    public TimeSpan Settles => TimeSpan.FromMinutes(2); // the script may still be running after contact is lost

    public bool Can(ChangeRequest request) => request is SetReservation;

    public async Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct)
    {
        var change = (SetReservation)request;
        var answer = await RunAsync(connection, change, apply: false, null, ct);
        var now = Read(answer);
        var network = answer.Text("interface");
        return new(
            [
                new($"Fixed address in {network}", now?.Ip, change.Value?.Ip),
                new("Name", now?.HostName, change.Value?.HostName),
                new("Description", now?.Description, change.Value?.Description),
            ],
            new SetReservation(change.Mac, change.Value?.Ip ?? change.Near, now), [.. answer.Items("notes").Select(n => n.GetString()!)]);
    }

    public async Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct)
    {
        var (change, undo) = ((SetReservation)request, (SetReservation)plan.Undo!);
        var answer = await RunAsync(connection, change, apply: true, undo.Value, ct);
        return new Applied(answer.Text("problem"), async token =>
        {
            // Whatever is there now is what this change left behind.
            var left = Read(await RunAsync(connection, undo, apply: false, null, token, isUndo: true));
            if (left != undo.Value && (await RunAsync(connection, undo, apply: true, left, token, isUndo: true)).Text("problem") is { } problem)
                throw new SourceException(problem);
        });
    }

    private static ReservedAddress? Read(JsonElement answer) =>
        answer.TryGetProperty("now", out var now) && now.ValueKind == JsonValueKind.Object ? new(now.Text("ip") ?? "", now.Text("hostname"), now.Text("description")) : null;

    private async Task<JsonElement> RunAsync(SourceConnection connection, SetReservation change, bool apply, ReservedAddress? expected, CancellationToken ct, bool isUndo = false)
    {
        // Checked again here, whatever the page let through.
        if (MacAddress.Parse(change.Mac) is not { } mac || !IsAddress(change.Near) || (change.Value is { } value && (!IsAddress(value.Ip) || value.HostName?.Length > 63 || value.Description?.Length > 200 || value.Description?.Any(char.IsControl) == true)))
            throw new ChangeRefusedException("This is not a reservation that Nexus can make.");
        PinnedSsh ssh;
        try
        {
            ssh = await PinnedSsh.ConnectAsync(connection, allowOldAlgorithms: false, ct);
        }
        catch (SourceException e) when (e is not UntrustedSourceException)
        {
            throw new ChangeRefusedException(e.Message, e);
        }
        using (ssh)
        {
            var answer = await PfSenseScripts.RunAsync(ssh, "reservation", new { mac = MacAddress.Format(mac), near = change.Near, after = Write(change.Value), expected = Write(expected), apply, undo = isUndo, versions }, ct);
            return answer.Text("refused") is { } why ? throw new ChangeRefusedException(why) : answer;
        }

        static object? Write(ReservedAddress? value) => value is null ? null : new { ip = value.Ip, hostname = value.HostName ?? "", description = value.Description ?? "" };
        static bool IsAddress(string text) => IPAddress.TryParse(text, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork && ip.ToString() == text;
    }

    private sealed class Applied(string? problem, Func<CancellationToken, Task> undo) : IAppliedChange
    {
        public string? Problem => problem;
        public Task KeepAsync(CancellationToken ct) => Task.CompletedTask;
        public Task UndoAsync(CancellationToken ct) => undo(ct);
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
