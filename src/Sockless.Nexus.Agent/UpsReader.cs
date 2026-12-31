using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Win32;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>Where the software for a UPS answers on this machine.</summary>
/// <param name="HasNut">The server of NUT is installed, so no answer is a problem.</param>
/// <param name="HasEaton">The same for Eaton UPS Companion. Without it, nobody is asked.</param>
internal sealed record UpsPlaces(int NutPort, bool HasNut, Uri Eaton, bool HasEaton)
{
    public static UpsPlaces Find() => new(3493, !OperatingSystem.IsWindows() && ((string[])["/usr/sbin/upsd", "/sbin/upsd", "/usr/local/sbin/upsd", "/usr/local/ups/sbin/upsd"]).Any(File.Exists),
        new("http://127.0.0.1:4679/euc-data.js"), OperatingSystem.IsWindows() && HasEatonService());

    [SupportedOSPlatform("windows")]
    private static bool HasEatonService() => Registry.GetValue(@"HKEY_LOCAL_MACHINE\SYSTEM\CurrentControlSet\Services\Eaton UPSCompanion", "ImagePath", null) is not null;
}

/// <summary>
/// Asks the software on this machine about the UPS that is connected to it: NUT, or Eaton UPS Companion. It only reads, needs no
/// password for that, and asks no other machine.
/// </summary>
internal sealed class UpsReader(Func<UpsPlaces> places)
{
    public static UpsReader OfThisMachine { get; } = new(UpsPlaces.Find);

    private const int MaxLines = 2000, MaxUps = 16;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(10), Look = TimeSpan.FromSeconds(15), WhileOnBattery = TimeSpan.FromMinutes(2);

    /// <summary>The names in NUT that repeat another one. Only what a driver says tells that, so it is remembered for when it says nothing.</summary>
    private readonly HashSet<string> _copies = [];

    public async Task<AgentReport> AddAsync(AgentReport report, CancellationToken ct)
    {
        var (found, problems) = await ReadAsync(ct);
        return report with { Ups = found, Problems = [.. report.Problems, .. problems] };
    }

    /// <summary>Waits until the next report. A power cut doesn't wait for that, so it keeps an eye on what was reported.</summary>
    /// <returns>Whether there is something to tell before its time.</returns>
    public async Task<bool> WaitAsync(TimeSpan time, List<UpsReport> known, CancellationToken ct, TimeSpan? look = null)
    {
        if (known.Count == 0)
        {
            await Task.Delay(time, ct);
            return false;
        }
        var step = look ?? Look;
        for (var since = Stopwatch.StartNew(); time - since.Elapsed is var left && left > TimeSpan.Zero;)
        {
            await Task.Delay(left < step ? left : step, ct);
            var (now, problems) = await ReadAsync(ct);
            if (problems.Count == 0 && !now.Select(Condition).SequenceEqual(known.Select(Condition)))
                return true;
            if (since.Elapsed >= WhileOnBattery && known.Exists(u => u.Power == UpsPower.Battery))
                return true;
        }
        return false;
    }

    /// <summary>What is worth telling at once. Charge and load change all the time.</summary>
    private static (string, bool, UpsPower, bool, bool, bool, bool, string?) Condition(UpsReport ups) => (ups.Id, ups.IsLost, ups.Power, ups.IsBatteryLow, ups.NeedsBattery, ups.IsOverloaded, ups.IsTesting, ups.Alarm);

    public async Task<(List<UpsReport> Found, List<string> Problems)> ReadAsync(CancellationToken ct)
    {
        var (found, problems, at) = (new List<UpsReport>(), new List<string>(), places());
        await TryAsync("NUT", () => ReadNutAsync(at, found, problems, ct));
        if (at.HasEaton)
            await TryAsync("Eaton UPS Companion", async () => found.Add(await ReadEatonAsync(at.Eaton, ct)));
        return (found, problems);

        async Task TryAsync(string what, Func<Task> read)
        {
            try
            {
                await read();
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                problems.Add($"The UPS could not be read from {what}: {(e is OperationCanceledException ? "it did not answer in time" : e.Message)}");
            }
        }
    }

    // ---- NUT, see docs/net-protocol.txt and docs/nut-names.txt there ----

    private async Task ReadNutAsync(UpsPlaces at, List<UpsReport> found, List<string> problems, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Limit);
        if (await ConnectAsync(at, limit.Token) is not { } client)
        {
            if (at.HasNut)
                problems.Add("NUT is installed, but its server (upsd) doesn't answer on this machine.");
            return;
        }
        using (client)
        {
            var stream = client.GetStream();
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var (names, refused) = await ListAsync("UPS");
            if (refused is not null)
                throw new IOException(refused);
            var all = names.Where(l => l.Count >= 2).Select(l => l[1]).ToHashSet();
            foreach (var line in names.Where(l => l.Count >= 2).Take(MaxUps))
            {
                var name = line[1];
                var (lines, error) = await ListAsync($"VAR {name}");
                var values = new Dictionary<string, string>();
                foreach (var value in lines.Where(l => l.Count >= 4))
                    values[value[2]] = value[3];
                if (error is null)
                    _copies.Remove(name);
                if (error is null && IsCopy(name, values, all))
                    _copies.Add(name);
                if (_copies.Contains(name))
                    continue;
                if (error is not (null or "DATA-STALE" or "DRIVER-NOT-CONNECTED"))
                    problems.Add($"NUT doesn't tell about {name}: {error}");
                else if (values.GetValueOrDefault("device.type", "ups") == "ups") // it also knows power strips and such
                    found.Add(FromNut(name, line.ElementAtOrDefault(2), error is null ? values : null));
            }
            await stream.WriteAsync("LOGOUT\n"u8.ToArray(), limit.Token);

            async Task<(List<List<string>> Lines, string? Error)> ListAsync(string what)
            {
                await stream.WriteAsync(Encoding.UTF8.GetBytes($"LIST {what}\n"), limit.Token);
                List<List<string>> answer = [];
                for (var i = 0; i < MaxLines; i++)
                {
                    var words = Words(await reader.ReadLineAsync(limit.Token) ?? throw new IOException("it hung up"));
                    switch (words)
                    {
                        case ["ERR", var error, ..]:
                            return ([], error);
                        case ["END", "LIST", ..]:
                            return (answer, null);
                        case ["BEGIN", ..]:
                            break;
                        default:
                            answer.Add(words);
                            break;
                    }
                }
                throw new IOException("its answer is too long");
            }
        }
    }

    /// <summary>
    /// The driver dummy-ups can repeat a UPS under a second name, for example because a NAS only asks for one name. When this machine
    /// lists the original too, that is the same UPS twice. A copy of a UPS on another machine stays: here it is the only one.
    /// </summary>
    internal static bool IsCopy(string name, Dictionary<string, string> values, HashSet<string> all)
    {
        if (values.GetValueOrDefault("driver.name") != "dummy-ups" || values.GetValueOrDefault("driver.parameter.port")?.Split('@', 2) is not [var original, var host] || original == name || !all.Contains(original))
            return false;
        host = host.StartsWith('[') ? host[1..].Split(']')[0] : host.Split(':')[0]; // the port may follow
        return host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
            || (IPAddress.TryParse(host, out var address) && (IPAddress.IsLoopback(address) || NetworkInterface.GetAllNetworkInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Any(a => a.Address.Equals(address))));
    }

    /// <summary>It can be told to listen on one address only, so the other ones of this machine are tried too.</summary>
    private static async Task<TcpClient?> ConnectAsync(UpsPlaces at, CancellationToken ct)
    {
        IEnumerable<IPAddress> addresses = [IPAddress.Loopback, IPAddress.IPv6Loopback];
        if (at.HasNut)
            addresses = addresses.Concat(NetworkInterface.GetAllNetworkInterfaces().SelectMany(i => i.GetIPProperties().UnicastAddresses).Select(a => a.Address).Where(a => a.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(a)));
        foreach (var address in addresses)
        {
            TcpClient? client = null;
            try
            {
                client = new(address.AddressFamily);
                await client.ConnectAsync(address, at.NutPort, ct);
                return client;
            }
            catch (SocketException)
            {
                client?.Dispose();
            }
        }
        return null;
    }

    /// <summary>Words with spaces are in quotes, and a backslash goes before a quote or another backslash.</summary>
    internal static List<string> Words(string line)
    {
        List<string> words = [];
        for (var i = 0; i < line.Length;)
        {
            if (line[i] == ' ')
            {
                i++;
                continue;
            }
            var (word, quoted) = (new StringBuilder(), false);
            for (; i < line.Length && (quoted || line[i] != ' '); i++)
                if (line[i] == '\\' && i + 1 < line.Length)
                    word.Append(line[++i]);
                else if (line[i] == '"')
                    quoted = !quoted;
                else
                    word.Append(line[i]);
            words.Add(word.ToString());
        }
        return words;
    }

    /// <param name="values">Null when NUT itself lost it.</param>
    internal static UpsReport FromNut(string name, string? description, Dictionary<string, string>? values)
    {
        var id = "nut:" + name;
        if (description is "" or "Unavailable" or "Description unavailable")
            description = null;
        if (values is null)
            return new(id) { Name = description, IsLost = true };

        string? Text(params string[] names) => names.Select(n => values.GetValueOrDefault(n)?.Trim()).FirstOrDefault(v => !string.IsNullOrEmpty(v));
        decimal? Number(string key) => decimal.TryParse(Text(key), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) ? number : null;
        int? Whole(string key) => Number(key) is { } number and > int.MinValue and < int.MaxValue ? (int)Math.Round(number) : null;

        var status = (Text("ups.status") ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return new(id)
        {
            Name = description, Manufacturer = Text("device.mfr", "ups.mfr"), Model = Text("device.model", "ups.model"), SerialNumber = Text("device.serial", "ups.serial"), Firmware = Text("ups.firmware"),
            IsLost = status.Contains("WAIT"), // it has only just started
            Power = status.Contains("OFF") ? UpsPower.Off : status.Contains("BYPASS") ? UpsPower.Bypass : status.Contains("OB") ? UpsPower.Battery : status.Contains("OL") ? UpsPower.Mains : UpsPower.Unknown,
            IsCharging = status.Contains("CHRG") ? true : status.Contains("DISCHRG") ? false : null,
            IsBatteryLow = status.Contains("LB"), NeedsBattery = status.Contains("RB"), IsOverloaded = status.Contains("OVER"), IsTesting = status.Contains("CAL"), Alarm = Text("ups.alarm"),
            ChargePercent = Whole("battery.charge"), RuntimeSeconds = Whole("battery.runtime"), LoadPercent = Whole("ups.load"), Watts = Whole("ups.realpower"),
            RatedWatts = Whole("ups.realpower.nominal"), RatedVoltAmperes = Whole("ups.power.nominal"),
            InputVolts = Number("input.voltage"), OutputVolts = Number("output.voltage"), BatteryVolts = Number("battery.voltage"), Temperature = Whole("ups.temperature"),
        };
    }

    // ---- Eaton UPS Companion ----

    private static async Task<UpsReport> ReadEatonAsync(Uri address, CancellationToken ct)
    {
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = Limit, MaxResponseContentBufferSize = 4 * 1024 * 1024 };
        using var question = new ByteArrayContent("""{"cmd":"getData","fromDate":0}"""u8.ToArray());
        question.Headers.ContentType = new MediaTypeHeaderValue("application/json");
        using var response = await http.PostAsync(address, question, ct);
        response.EnsureSuccessStatusCode();
        return FromEaton(await response.Content.ReadAsByteArrayAsync(ct));
    }

    internal static UpsReport FromEaton(byte[] json)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("status", out var status) || status.ValueKind != JsonValueKind.Object)
            throw new IOException("its answer has no status");
        root.TryGetProperty("deviceInfo", out var info);

        static string? Text(JsonElement of, string name) => of.ValueKind == JsonValueKind.Object && of.TryGetProperty(name, out var value) && value.ValueKind is JsonValueKind.String or JsonValueKind.Number && value.ToString().Trim() is { Length: > 0 } text ? text : null;
        int? Number(string name) => decimal.TryParse(Text(status, name), NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && number is >= 0 and < int.MaxValue ? (int)Math.Round(number) : null; // -1 stands for unknown
        bool Is(string name) => Number(name) > 0;

        const string Id = "eaton";
        if (Is("comLost"))
            return new(Id) { IsLost = true };
        return new(Id)
        {
            Manufacturer = "Eaton", Model = Text(info, "name") ?? Text(status, "product"), SerialNumber = Text(status, "serialNumber"), Firmware = Text(status, "firmwareVersion"),
            Power = Number("outputStatus") == 0 ? UpsPower.Off : Number("acPresent") switch { null => UpsPower.Unknown, 0 => UpsPower.Battery, _ => UpsPower.Mains },
            IsCharging = Is("charging") ? true : Is("discharging") ? false : null, IsBatteryLow = Is("batteryLow") || Is("shutdownImminent"), NeedsBattery = Is("batteryFault"), IsOverloaded = Is("overload"),
            Alarm = Is("internalFailure") ? "Internal failure" : null,
            // It calls the volt-amperes nominalPower. The time is in seconds.
            ChargePercent = Number("batteryCapacity"), RuntimeSeconds = Number("batteryRunTime"), LoadPercent = Number("outputLoadLevel"), Watts = Number("outputPower"), RatedVoltAmperes = Number("nominalPower"),
        };
    }
}
