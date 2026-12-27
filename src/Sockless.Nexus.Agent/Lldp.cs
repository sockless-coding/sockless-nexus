using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>Asks a running lldpd what is on the other end of the cables. Without lldpd there is nothing to ask.</summary>
internal static class Lldp
{
    public static void AddNeighbours(List<InterfaceReport> interfaces, List<string> notes)
    {
        if (!Path.Exists("/run/lldpd.socket") && !Path.Exists("/run/lldpd/lldpd.socket") && !Path.Exists("/var/run/lldpd.socket"))
            return;
        try
        {
            // Fixed words only. json0 is the form that always has the same structure.
            using var process = Process.Start(new ProcessStartInfo("lldpcli", ["-f", "json0", "show", "neighbors"]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
            process.ErrorDataReceived += (_, _) => { };
            process.BeginErrorReadLine();
            var output = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit(TimeSpan.FromSeconds(10)))
            {
                process.Kill();
                throw new IOException("no answer");
            }
            if (process.ExitCode != 0)
                throw new IOException($"exit code {process.ExitCode}");
            foreach (var (name, neighbour) in Parse(output.Result))
                interfaces.Find(i => i.Name == name)?.Neighbours.Add(neighbour);
        }
        catch (Exception e) when (e is IOException or Win32Exception or JsonException or InvalidOperationException)
        {
            notes.Add($"lldpd runs, but could not be asked: {e.Message}");
        }
    }

    public static List<(string Interface, NeighbourReport Neighbour)> Parse(string json)
    {
        List<(string, NeighbourReport)> found = [];
        using var document = JsonDocument.Parse(json);
        foreach (var item in Items(document.RootElement, "lldp").SelectMany(l => Items(l, "interface")))
        {
            if (item.TryGetProperty("via", out var via) && via.GetString() != "LLDP") // it also speaks the protocols of vendors
                continue;
            var (chassis, port) = (Items(item, "chassis").FirstOrDefault(), Items(item, "port").FirstOrDefault());
            found.Add((item.GetProperty("name").GetString() ?? "", new(Value(chassis, "id"), Value(port, "id"), Value(port, "descr"), Value(chassis, "name"))));
        }
        return found;

        static IEnumerable<JsonElement> Items(JsonElement parent, string name) =>
            parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(name, out var list) && list.ValueKind == JsonValueKind.Array ? list.EnumerateArray() : [];
        static string? Value(JsonElement parent, string name) => Items(parent, name).Select(v => v.TryGetProperty("value", out var value) ? value.GetString() : null).FirstOrDefault();
    }
}
