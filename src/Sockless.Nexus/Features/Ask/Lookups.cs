using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.LanguageModels;

namespace Sockless.Nexus.Features.Ask;

/// <param name="Text">For the model.</param>
/// <param name="Step">For the person.</param>
public sealed record Found(string Text, QuestionStep Step);

/// <summary>
/// What the language model may look up. All of it only reads what Nexus stored: nothing here changes, collects or switches anything, and
/// nothing may be added that does. What a person may not see, their question can't find either.
/// </summary>
public sealed class Lookups(NexusDbContext db, OutageReader outages, BackupReader backups, ExposureReader exposures)
{
    private const int MaxText = 7000, MaxLinks = 8, MaxRows = 40;

    private sealed record Lookup(ModelTool Tool, string Capability, Func<Arguments, CancellationToken, Task<Found>> Run);

    /// <summary>A model can leave something out, or give a number as text.</summary>
    private sealed class Arguments(JsonElement json)
    {
        public string? Text(string name) => json.ValueKind == JsonValueKind.Object && json.TryGetProperty(name, out var value)
            ? (value.ValueKind == JsonValueKind.String ? value.GetString() : value.ValueKind == JsonValueKind.Number ? value.GetRawText() : null).OrNull() is { } text ? LanguageModel.Line(text, 100) : null : null;
        public int Number(string name, int otherwise, int most) => int.TryParse(Text(name), CultureInfo.InvariantCulture, out var number) ? Math.Clamp(number, 1, most) : otherwise;
    }

    private Lookup[] All =>
    [
        new(Tool("find_devices", "Lists devices, virtual machines and containers on the network, with kind, addresses and status. Without arguments it lists all of them.",
            ("text", "Words to search for: part of a name, address, MAC address, maker, model or software."), ("status", "active or missing. Leave out for both."), ("kind", "Such as switch, router, server, virtual machine, container, access point, storage.")), Capabilities.View, FindAsync),
        new(Tool("get_device", "Everything that is known about one device: addresses, hardware, disk space, battery, what it runs on, what runs on it, where it is plugged in, backups, updates, vulnerabilities, sites and problems.", ("!device", "Its name or address.")), Capabilities.RunCollections, GetAsync),
        new(Tool("what_stops_without", "What else goes off or loses the network when a device is off or is taken away, and in which order to shut down.", ("!device", "Its name or address.")), Capabilities.View, WithoutAsync),
        new(Tool("most_needed", "The devices that take the most with them when they fail, the worst first. For single points of failure."), Capabilities.View, NeededAsync),
        new(Tool("history", "What happened on the network, the newest first: new, missing and returned devices, changes, other software, other addresses, problems that began or were solved. To find a cause, leave out the text: the cause is mostly a change of something else, shortly before.",
            ("text", "Only what has these words in it, such as the name of a device."), ("days", "How many days back. 30 when left out, at most 365.")), Capabilities.View, HistoryAsync),
        new(Tool("current_problems", "What is wrong right now, and devices that are missing."), Capabilities.View, ProblemsAsync),
        new(Tool("backups", "When each virtual machine and container was last backed up, and which have no backup.", ("text", "Only machines with this in their name.")), Capabilities.View, BackupsAsync),
        new(Tool("waiting_updates", "How many updates wait on each machine, how many known vulnerabilities each has, and which need a restart."), Capabilities.RunCollections, UpdatesAsync),
        new(Tool("networks", "All networks and VLANs, with their range, gateway, how many addresses are in use, and the next free address."), Capabilities.View, NetworksAsync),
        new(Tool("published_sites", "Websites that are published by the reverse proxy, who gets in, and which container and device answer."), Capabilities.View, SitesAsync),
    ];

    public List<ModelTool> For(ClaimsPrincipal user) => [.. All.Where(l => user.Can(l.Capability)).Select(l => l.Tool)];

    /// <summary>Checks again whether this person may, because a model can ask for something that it wasn't offered.</summary>
    public async Task<Found> RunAsync(ClaimsPrincipal user, ModelCall call, CancellationToken ct)
    {
        if (All.FirstOrDefault(l => l.Tool.Name == call.Name && user.Can(l.Capability)) is not { } lookup)
            return new("There is no such lookup.", new("Something that Nexus doesn't look up", []));
        var found = await lookup.Run(new(call.Arguments), ct);
        return found with { Text = found.Text.Length > MaxText ? found.Text[..MaxText] + "\n(The rest was left out. Ask for something more specific.)" : found.Text, Step = found.Step with { Links = [.. found.Step.Links.DistinctBy(l => l.Url).Take(MaxLinks)] } };
    }

    /// <param name="parameters">All are text. One that begins with ! has to be there.</param>
    private static ModelTool Tool(string name, string description, params (string Name, string Description)[] parameters)
    {
        var properties = new JsonObject();
        foreach (var (key, words) in parameters)
            properties[key.TrimStart('!')] = new JsonObject { ["type"] = "string", ["description"] = words };
        return new(name, description, new() { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. parameters.Where(p => p.Name[0] == '!').Select(p => (JsonNode)p.Name[1..])]) });
    }

    private static string Name(Device device) => LanguageModel.Line(device.Name, 80);
    private static QuestionLink Link(Device device) => new(device.Name, $"/devices/{device.Id}");
    private static string Lines(IEnumerable<string> lines, string empty, int most = MaxRows)
    {
        var all = lines.ToList();
        return all.Count == 0 ? empty : string.Join('\n', all.Take(most).Select(l => $"- {LanguageModel.Line(l, 2000)}")) + (all.Count > most ? $"\n- and {all.Count - most} more, which are not in this list" : "");
    }
    private static string Names(IEnumerable<Device> devices, int most = 30)
    {
        var all = devices.Select(Name).ToList();
        return string.Join(", ", all.Take(most)) + (all.Count > most ? $" and {all.Count - most} more" : "");
    }
    private static IEnumerable<IPAddress> Addresses(Device device) => device.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip).Distinct().OrderBy(a => a.AddressFamily).ThenBy(Network.SortKey);

    private Task<List<Device>> DevicesAsync(CancellationToken ct) => db.Devices.AsNoTracking().Where(d => d.Status != DeviceStatus.Retired).Include(d => d.Interfaces).ThenInclude(i => i.Addresses).AsSplitQuery().ToListAsync(ct);

    /// <summary>One device, or what to tell the model when it isn't clear which. Nexus never guesses either.</summary>
    private static (Device? Device, string Problem) Pick(IReadOnlyCollection<Device> devices, string? asked)
    {
        if (asked is null)
            return (null, "Say which device.");
        var exact = devices.Where(d => string.Equals(d.Name, asked, StringComparison.OrdinalIgnoreCase) || Addresses(d).Any(a => a.ToString() == asked)).ToList();
        if (exact.Count == 0)
            exact = [.. devices.Where(d => DeviceSearch.Matches(d, asked))];
        return exact switch
        {
            [var one] => (one, ""),
            [] => (null, $"Nexus knows no device \"{asked}\". Search with other words, or say that it isn't known."),
            _ => (null, $"Several devices fit \"{asked}\". Ask again with one of these, by its address when the names are the same:\n{Lines(exact.Select(Describe), "", 15)}"),
        };
    }

    private static string Describe(Device device) => $"{Name(device)}: {device.KindName}{(device.Status == DeviceStatus.Missing ? ", MISSING: no source sees it any more" : device.IsRunning == false ? ", turned off" : "")}{(Addresses(device).Take(3).ToList() is { Count: > 0 } ips ? $", {string.Join(", ", ips)}" : "")}";

    private async Task<Found> FindAsync(Arguments asked, CancellationToken ct)
    {
        var (text, status, kind) = (asked.Text("text"), asked.Text("status"), asked.Text("kind"));
        var devices = await DevicesAsync(ct);
        var found = devices.Where(d => text is not null || !d.IsTransient).Where(d => DeviceSearch.Matches(d, text))
            .Where(d => status is null || (string.Equals(status, "missing", StringComparison.OrdinalIgnoreCase) ? d.Status == DeviceStatus.Missing : !string.Equals(status, "active", StringComparison.OrdinalIgnoreCase) || d.Status == DeviceStatus.Active))
            .Where(d => kind is null || Same(d.KindName, kind) || Same(d.Kind.ToString(), kind)).OrderBy(d => Labels.SortKey(d.Name), StringComparer.Ordinal).ToList();
        var words = string.Join(", ", ((string?[])[text is null ? null : $"\"{text}\"", kind, status]).OfType<string>());
        var hint = found.Count == 0 && kind is not null ? $" The kinds here are: {string.Join(", ", devices.Select(d => d.KindName).Distinct().Order())}." : "";
        return new($"{found.Count} found.\n{Lines(found.Select(Describe), $"No device fits.{hint}", 60)}", new(words == "" ? "All devices" : $"Devices: {words}", found.Count <= MaxLinks ? [.. found.Select(Link)] : [new("Devices", text is null ? "/devices" : $"/devices?q={Uri.EscapeDataString(text)}")]));

        static bool Same(string a, string b) => string.Equals(a.Replace(" ", ""), b.Replace(" ", "").Replace("_", "").TrimEnd('s'), StringComparison.OrdinalIgnoreCase);
    }

    private async Task<Found> GetAsync(Arguments asked, CancellationToken ct)
    {
        var read = await outages.ReadAsync(ct);
        var (device, problem) = Pick([.. read.Network.Devices.Values.Where(d => d.Status != DeviceStatus.Retired)], asked.Text("device"));
        return device is null ? new(problem, new($"The device \"{asked.Text("device")}\"", [])) : new(await AboutAsync(device, read, ct), new($"Everything about {device.Name}", [Link(device)]));
    }

    /// <summary>Also used to explain a problem of a device.</summary>
    public async Task<string?> AboutAsync(Guid id, CancellationToken ct)
    {
        var read = await outages.ReadAsync(ct);
        return read.Network.Devices.GetValueOrDefault(id) is { } device ? await AboutAsync(device, read, ct) : null;
    }

    private async Task<string> AboutAsync(Device device, OutageReader.Result read, CancellationToken ct)
    {
        var devices = read.Network.Devices;
        List<string> lines = [Describe(device)];
        Add("Maker and model", string.Join(" ", ((string?[])[device.Manufacturer, device.Model]).OfType<string>()));
        Add("Software", device.Software);
        Add("Location", new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct)).Path(device.LocationId));
        Add("Runs on", device.HostId is { } host && devices.TryGetValue(host, out var on) ? Name(on) : null);
        Add("Runs on it", Names(devices.Values.Where(d => d.HostId == device.Id && d.Status != DeviceStatus.Retired)));
        Add("Network", string.Join("; ", read.Network.Topology.Of(device.Id).Take(30).Select(c => (Own: c.EndOf(device.Id), Other: c.OtherEnd(device.Id), c.IsWireless, IsUplink: c.Uplink.DeviceId == device.Id)).Where(c => devices.ContainsKey(c.Other.DeviceId) && !devices[c.Other.DeviceId].IsTransient)
            .Select(c => c.IsUplink ? $"{Name(devices[c.Other.DeviceId])} is connected to it{(c.IsWireless ? " over Wi-Fi" : Port(device, c.Own) is { } at ? $" on {at}" : "")}"
                : $"it is connected to {Name(devices[c.Other.DeviceId])}{(c.IsWireless ? " over Wi-Fi" : Port(devices[c.Other.DeviceId], c.Other) is { } other ? $" on {other}" : "")}")));
        Add("Gets its power from", Names(read.Cables.Where(c => c.Kind == CableKind.Power && c.FromId == device.Id).Select(c => devices.GetValueOrDefault(c.ToId)).OfType<Device>()));
        Add("Warranty ends", device.WarrantyEndsOn?.ToString("yyyy-MM-dd"));
        Add("Support ends", device.SupportEndsOn?.ToString("yyyy-MM-dd"));

        var said = read.Network.Records.Where(r => r.DeviceId == device.Id && r.MissingSince is null).Select(r => r.Facts).ToList();
        if (HardwareFact.Combine(said.Select(f => f.Hardware).OfType<HardwareFact>()) is { } hardware)
        {
            Add("Hardware", string.Join(", ", ((string?[])[hardware.Processor, hardware.Cores is { } cores ? $"{cores} cores" : null, hardware.MemoryBytes is { } memory ? $"{Labels.Size(memory)} memory" : null]).OfType<string>()));
            Add("Storage", string.Join("; ", hardware.Storage.Take(30).Select(s => $"{s.Name}{(s.Detail is { } detail ? $" ({detail})" : "")}{(s.SizeBytes is { } size ? $", {Labels.Size(size, true)}" : "")}{(s.FreeBytes is { } free ? $", {Labels.Size(free, true)} free" : "")}{(s.State is { } state ? $", {state.Text}" : "")}")));
        }
        Add("UPS", said.Select(f => f.Ups).OfType<UpsFact>().FirstOrDefault() is { } ups ? $"{Labels.Power(ups).Words}{(ups.Charge is { } charge ? $", charged {charge}%" : "")}{(ups.Load is { } load ? $", load {load}%" : "")}{(ups.RuntimeSeconds is { } seconds ? $", lasts {Labels.Lasts(seconds)}" : "")}" : null);

        var kept = await backups.ReadAsync(ct);
        if (device.IsVirtual)
            lines.Add(kept.Entries.Where(e => e.Machine?.Id == device.Id && e.Item.LastAt is not null).MaxBy(e => e.Item.LastAt) is { } last ? $"Last backup: {Labels.Time(last.Item.LastAt!.Value)} on {last.Server.Source.Name}{(last.IsOld(kept.Days) ? $", which is older than {kept.Days} days" : "")}"
                : kept.Servers.Count == 0 ? "Last backup: not known, because Nexus reads no backup server" : "Last backup: none that Nexus knows of");

        var agents = await db.Records.Where(r => r.DeviceId == device.Id && r.Key == "host" && db.Machines.Any(m => m.SourceId == r.SourceId)).Select(r => r.SourceId).ToListAsync(ct);
        if (agents.Count > 0)
        {
            var machine = await db.Machines.AsNoTracking().FirstAsync(m => agents.Contains(m.SourceId), ct);
            lines.Add($"Updates that wait: {await db.Software.CountAsync(i => i.SourceId == machine.SourceId && i.Available != null, ct)}, of which {await db.Software.CountAsync(i => i.SourceId == machine.SourceId && i.Available != null && i.IsSecurity, ct)} for security{(machine.RestartNeeded ? ". It needs a restart" : "")}");
            lines.Add($"Known vulnerabilities that an update solves: {await db.Findings.Where(f => f.SourceId == machine.SourceId && f.Fixed != null).Select(f => f.Cve).Distinct().CountAsync(ct)}");
        }
        else
        {
            lines.Add((await db.ReadUpdatesAsync(DateTimeOffset.UtcNow, ct, device.Id)).FirstOrDefault() is { Facts: { IsKnown: true } updates } ? $"Updates that wait: {updates.Waiting.Count}" : "Updates that wait: not known, no agent and no source says it");
        }

        Add("Websites it answers for", string.Join(", ", read.Sites.Where(e => e.Destination!.Device!.Id == device.Id).Select(e => e.Site.Facts.Address + e.Path).Distinct()));
        Add("Containers", string.Join(", ", read.Published.Hosts.Where(h => h.MissingSince is null && read.Published.Exposures.DeviceOf(h)?.Device.Id == device.Id).SelectMany(h => h.Facts.Containers).Select(c => $"{c.Name} ({c.State ?? "state not known"})").Take(40)));
        agents.Add(device.Id);
        Add("Problems now", string.Join("; ", (await db.Alerts.AsNoTracking().Where(a => a.OpenedAt != null && agents.Contains(a.SubjectId)).ToListAsync(ct)).Select(a => $"{a.Title}. {a.Message}")));
        return Lines(lines, "");

        void Add(string what, string? value)
        {
            if (value.OrNull() is { } known)
                lines.Add($"{what}: {known}");
        }
        static string? Port(Device device, LinkEnd end) => device.Interfaces.Find(i => i.Id == end.InterfaceId)?.Name.OrNull() is { } name ? $"port {name}" : null;
    }

    private async Task<Found> WithoutAsync(Arguments asked, CancellationToken ct)
    {
        var read = await outages.ReadAsync(ct);
        var (device, problem) = Pick([.. read.Network.Devices.Values.Where(d => d.Status != DeviceStatus.Retired)], asked.Text("device"));
        if (device is null)
            return new(problem, new($"What stops without \"{asked.Text("device")}\"", []));
        var outage = read.Without(device);
        List<string> lines =
        [
            outage.Off.Count == 0 ? "Goes off with it: nothing that Nexus knows of" : $"Goes off with it: {string.Join(", ", outage.Off.Take(40).Select(l => $"{Name(l.Device)} ({Why(l)} {Name(l.Cause)})"))}{(outage.Off.Count > 40 ? $" and {outage.Off.Count - 40} more" : "")}",
            outage.CutOff.Count == 0 ? "Stays on but loses the network: nothing that Nexus knows of" : $"Stays on but loses the network: {Names(outage.CutOff.Select(l => l.Device), 40)}",
        ];
        if (outage.Routers.Count > 0)
            lines.Add($"The router is gone too ({Names(outage.Routers)}): networks don't reach each other or the internet.");
        if (read.SitesOf(outage).Select(e => e.Site.Facts.Address).Distinct().ToList() is { Count: > 0 } sites)
            lines.Add($"Websites that stop: {string.Join(", ", sites.Take(20))}");
        if (read.TakesNexus(outage))
            lines.Add("Nexus itself runs there, so this page is gone too.");
        var order = ShutdownOrder.Of([.. outage.Off.Select(l => l.Device), device]);
        if (order.Sum(s => s.Count) > 1)
            lines.Add($"Order to shut down: {string.Join("; then ", order.Select(s => Names(s)))}");
        if (!read.KnowsPower)
            lines.Add("No power cables were entered in Nexus, so what loses its power is not known.");
        if (outage.Unplaced.Count > 0)
            lines.Add($"Of {outage.Unplaced.Count} devices Nexus doesn't know where they are plugged in, so they may be affected too.");
        return new($"Without {Name(device)}:\n{Lines(lines, "")}", new($"What stops without {device.Name}", [new($"What stops without {device.Name}", $"/devices/{device.Id}/outage"), Link(device)]));

        static string Why(Loss loss) => loss.Kind switch { LossKind.Host => "runs on", LossKind.Power => "power from", _ => "power over the cable from" };
    }

    private async Task<Found> NeededAsync(Arguments asked, CancellationToken ct)
    {
        var read = await outages.ReadAsync(ct);
        var points = read.WeakPoints(ct);
        return new($"{Lines(points.Select(p => $"{Name(p.Device)}: {p.Outage.Off.Count} go off with it ({Names(p.Outage.Off.Select(l => l.Device), 8)}), {p.Outage.CutOff.Count} lose the network ({Names(p.Outage.CutOff.Select(l => l.Device), 8)}), {p.Sites} websites stop{(p.TakesRouter ? ", and there is no router any more" : "")}"), "Nothing depends on anything, as far as Nexus knows.", 20)}\n{(read.KnowsPower ? "" : "No power cables were entered, so power is not counted. ")}{read.Unplaced} devices have no known place in the network.",
            new("The devices that others need", [new("Weak points", "/topology/weak-points"), .. points.Take(5).Select(p => Link(p.Device))]));
    }

    private async Task<Found> HistoryAsync(Arguments asked, CancellationToken ct)
    {
        var (text, days) = (asked.Text("text"), asked.Number("days", 30, HistoryEvent.Kept.Days));
        var since = DateTimeOffset.UtcNow.AddDays(-days);
        // By the device too: it can have had another name then.
        HashSet<Guid> named = text is null ? [] : [.. (await DevicesAsync(ct)).Where(d => string.Equals(d.Name, text, StringComparison.OrdinalIgnoreCase) || Addresses(d).Any(a => a.ToString() == text)).Select(d => d.Id)];
        // In memory: a year of a home lab is small, and names can have signs in them that mean something in a pattern.
        var events = (await db.Events.AsNoTracking().Where(e => e.At >= since).OrderByDescending(e => e.At).ThenByDescending(e => e.Id).Take(5000).ToListAsync(ct))
            .Where(e => text is null || (e.DeviceId is { } id && named.Contains(id)) || $"{e.Subject} {e.Text}".Contains(text, StringComparison.OrdinalIgnoreCase)).ToList();
        return new($"{events.Count} in the last {days} days. Times are in UTC.\n{Lines(events.Select(e => $"{Labels.Time(e.At)} {(e.Subject == "" ? "" : e.Subject + ": ")}{e.Text}"), "Nexus saw nothing of this happen.")}",
            new($"The history of the last {days} days{(text is null ? "" : $" with \"{text}\"")}", [new("History", named.Count == 1 ? $"/history?device={named.First()}" : "/history")]));
    }

    private async Task<Found> ProblemsAsync(Arguments asked, CancellationToken ct)
    {
        var alerts = await db.Alerts.AsNoTracking().Where(a => a.OpenedAt != null).OrderBy(a => a.FirstSeen).ToListAsync(ct);
        var missing = await db.Devices.AsNoTracking().Include(d => d.Interfaces).Where(d => d.Status == DeviceStatus.Missing && !d.IsTransient).ToListAsync(ct);
        return new($"Problems: {alerts.Count}\n{Lines(alerts.Select(a => $"{a.Title}. {a.Message} Since {Labels.Time(a.FirstSeen)}."), "None that Nexus knows of.")}\nMissing devices: {missing.Count}\n{Lines(missing.Select(Name), "None.")}",
            new("What is wrong now", [new("Overview", "/overview"), .. missing.Select(Link)]));
    }

    private async Task<Found> BackupsAsync(Arguments asked, CancellationToken ct)
    {
        var text = asked.Text("text");
        var read = await backups.ReadAsync(ct);
        if (read.Servers.Count == 0)
            return new("Not known: Nexus reads no backup server.", new("Backups", [new("Backups", "/backups")]));
        bool Fits(string name) => text is null || name.Contains(text, StringComparison.OrdinalIgnoreCase);
        var newest = read.Entries.GroupBy(e => e.Machine?.Name ?? e.Item.Name).Where(g => Fits(g.Key)).Select(g => (Name: g.Key, Entry: g.MaxBy(e => e.Item.LastAt ?? DateTimeOffset.MinValue)!)).OrderBy(x => x.Entry.Item.LastAt ?? DateTimeOffset.MinValue).ToList();
        var without = read.Without.Where(d => Fits(d.Name)).ToList();
        return new($"A backup is called old after {read.Days} days. Times are in UTC, the oldest first.\n{Lines(newest.Select(x => $"{x.Name}: {(x.Entry.Item.LastAt is { } at ? Labels.Time(at) : "never finished")} on {x.Entry.Server.Source.Name}{(x.Entry.IsOld(read.Days) ? ", OLD" : "")}{(x.Entry.Machine is null ? ", not matched with a device" : "")}"), "No backup fits.", 60)}\nWithout any backup on a Proxmox Backup Server: {(without.Count == 0 ? "none" : Names(without, 60))}",
            new(text is null ? "All backups" : $"Backups with \"{text}\"", [new("Backups", "/backups"), new("Without a backup", "/backups?view=without")]));
    }

    private async Task<Found> UpdatesAsync(Arguments asked, CancellationToken ct)
    {
        var waiting = await db.Software.Where(i => i.Available != null).GroupBy(i => i.SourceId).Select(g => new { g.Key, All = g.Count(), Security = g.Count(i => i.IsSecurity) }).ToDictionaryAsync(g => g.Key, ct);
        var holes = (await db.Findings.AsNoTracking().Where(f => f.Fixed != null).Select(f => new { f.SourceId, f.Cve, f.IsExploited }).Distinct().ToListAsync(ct)).ToLookup(f => f.SourceId);
        var machines = await db.Machines.AsNoTracking().Join(db.Sources.Where(s => s.Enabled), m => m.SourceId, s => s.Id, (m, s) => new { Machine = m, s.Name }).ToListAsync(ct);
        var others = await db.ReadUpdatesAsync(DateTimeOffset.UtcNow, ct);
        var lines = machines.Select(m => (Count: waiting.GetValueOrDefault(m.Machine.SourceId)?.All ?? 0, Text: $"{m.Name}: {waiting.GetValueOrDefault(m.Machine.SourceId)?.All ?? 0} updates, {waiting.GetValueOrDefault(m.Machine.SourceId)?.Security ?? 0} for security; {holes[m.Machine.SourceId].Select(f => f.Cve).Distinct().Count()} known vulnerabilities that an update solves, {holes[m.Machine.SourceId].Count(f => f.IsExploited)} used in attacks{(m.Machine.RestartNeeded ? "; needs a restart" : "")}"))
            .Concat(others.Select(o => (Count: o.Facts.IsKnown ? o.Facts.Waiting.Count : 0, Text: $"{o.Device.Name}: {(o.Facts.IsKnown ? $"{o.Facts.Waiting.Count} updates, to install on the device itself" : $"not known. {o.Facts.Reason}")}")));
        return new($"{Lines(lines.OrderByDescending(l => l.Count).Select(l => l.Text), "Not known: no agent and no source says anything about updates.", 60)}\nOf devices that are not in this list, nothing about updates is known.",
            new("Waiting updates", [new("Updates", "/software/updates"), new("Vulnerabilities", "/software/vulnerabilities")]));
    }

    private async Task<Found> NetworksAsync(Arguments asked, CancellationToken ct)
    {
        var used = (await DevicesAsync(ct)).SelectMany(Addresses).Distinct().ToList();
        var ranges = (await db.Ranges.AsNoTracking().ToListAsync(ct)).ToLookup(r => r.NetworkId);
        var networks = (await db.Networks.AsNoTracking().ToListAsync(ct)).OrderBy(n => n.VlanId ?? 0).ThenBy(n => n.Name, StringComparer.OrdinalIgnoreCase).ToList();
        return new(Lines(networks.Select(n => $"{n.Name}: {n.Prefix?.ToString() ?? "range not known"}{(n.VlanId is { } vlan ? $", VLAN {vlan}" : "")}{(n.Gateway is { } gateway ? $", gateway {gateway}" : "")}, {used.Count(n.Contains)} addresses in use{(AddressPlan.Of(n, ranges[n.Id], used) is { } plan ? $", {plan.Free} free, next free {plan.NextFree?.ToString() ?? "none"}" : "")}"), "No networks are known."),
            new("Networks", [new("Networks", "/networks"), .. networks.Select(n => new QuestionLink(n.Name, $"/networks/{n.Id}"))]));
    }

    private async Task<Found> SitesAsync(Arguments asked, CancellationToken ct)
    {
        if (!await db.Sources.AnyAsync(s => s.Kind == SourceKind.Gate, ct))
            return new("Not known: Nexus doesn't read Sockless Gate.", new("Published sites", [new("Exposures", "/exposures")]));
        var read = await exposures.ReadAsync(await DevicesAsync(ct), ct);
        var lines = read.Sites.SelectMany(s => read.Entries(s).Select(e => $"{s.Facts.Address}{e.Path}: {(!s.Facts.IsEnabled ? "turned off" : e.Access.IsOpen ? $"reachable from the internet, {e.Access.Name.OrNull() ?? "access not known"}" : "only from the own network")}, {(e.SignIn is { } service ? $"sign-in with {service}" : "no sign-in in front")}, {(e.Destination is { } to ? $"leads to {string.Join(" on ", ((string?[])[to.Container?.Name, to.Device?.Name]).OfType<string>()).OrNull() ?? "something not known"}" : "sends visitors on to another site")}"));
        return new($"{Lines(lines, "Nothing is published.", 60)}\nPorts that the router forwards by itself are not in this list.", new("Published sites", [new("Exposures", "/exposures?view=table")]));
    }
}
