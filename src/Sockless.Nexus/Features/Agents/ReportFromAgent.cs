using System.Net;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Features.Agents;

/// <summary>Takes what an agent says, and tells it what to look at next. Anonymous for sign-in: the credential of the agent is checked here.</summary>
public static class ReportFromAgent
{
    private const int MaxInterfaces = 256, MaxAddresses = 64, MaxNeighbours = 16, MaxDisks = 128, MaxSeen = 8192, MaxLines = 20, MaxUps = 16;
    private static readonly TimeSpan MinWait = TimeSpan.FromSeconds(10);

    public static void Map(IEndpointRouteBuilder app) => app.MapPost(AgentProtocol.ReportPath, async (HttpContext context, NexusDbContext db, Reconciler reconciler, DatabaseStartup database, CancellationToken ct) =>
    {
        if (!database.IsReady)
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        // Before the body is read.
        if (AgentRequest.CredentialHash(context) is not { } hash)
            return Results.Unauthorized();
        if (await db.Agents.AsNoTracking().FirstOrDefaultAsync(a => a.CredentialHash == hash, ct) is not { } sender)
            return Results.Unauthorized();
        var started = DateTimeOffset.UtcNow;
        if (started - sender.LastReportAt < MinWait)
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);
        if (await AgentRequest.ReadAsync(context, ProtocolJson.Default.AgentReport, ct) is not { } report)
            return Results.BadRequest();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.LockAsync(NexusLock.Inventory, ct);
        if (await db.Agents.FirstOrDefaultAsync(a => a.CredentialHash == hash, ct) is not { } agent || await db.Sources.FirstOrDefaultAsync(s => s.Id == agent.SourceId, ct) is not { } source)
            return Results.Unauthorized(); // removed in the meantime
        if (agent.Return(source, started) is { } absence)
        {
            db.AgentAbsences.Add(absence);
            var old = started - AbsencePattern.Kept;
            await db.AgentAbsences.Where(a => a.SourceId == source.Id && a.Until < old).ExecuteDeleteAsync(ct);
        }
        (agent.Version, agent.System, agent.LastContactAt, agent.LastReportAt) = (AgentRequest.Clean(report.Version) ?? "", AgentRequest.Clean(report.System) ?? "", started, started);
        agent.Networks = [.. Some(report.Networks).Take(MaxAddresses).Where(IsScannable).Distinct()];
        var snapshot = Understand(report, agent.ScanNetworks);
        await RecogniseUpsAsync(db, source.Id, snapshot, ct);
        await CollectionRunner.SaveAsync(db, reconciler, source, snapshot, null, started, ct);
        if (report.Software is { } software)
            await SoftwareOfAgent.SaveAsync(db, source.Id, software, report.SoftwareHash, ct);
        var known = await db.Machines.Where(m => m.SourceId == source.Id).Select(m => m.Hash).FirstOrDefaultAsync(ct);
        await transaction.CommitAsync(ct);
        return Results.Json(new ReportResponse(source.IntervalMinutes, agent.ScanNetworks) { SoftwareHash = known }, ProtocolJson.Default.ReportResponse);
    }).AllowAnonymous().DisableAntiforgery().WithMetadata(new RequestSizeLimitAttribute(AgentProtocol.MaxReportBytes));

    public static bool IsScannable(string text) => IPNetwork.TryParse(text, out var network) && network.BaseAddress.GetAddressBytes().Length == 4 && network.PrefixLength >= AgentProtocol.MinScanPrefix && network.ToString() == text;

    /// <summary>JSON can hold null in a list, whatever the type says.</summary>
    private static IEnumerable<T> Some<T>(IEnumerable<T> list) where T : class => list.OfType<T>();

    /// <summary>In the shared vocabulary, with only what an agent may say. It can't call itself a switch, or see addresses outside the networks it was given.</summary>
    public static Snapshot Understand(AgentReport report, IReadOnlyCollection<string> scanNetworks)
    {
        var snapshot = new Snapshot();
        snapshot.Problems.AddRange(report.Problems.Take(MaxLines).Select(AgentRequest.Clean).OfType<string>());
        snapshot.Notes.AddRange(report.Notes.Take(MaxLines).Select(AgentRequest.Clean).OfType<string>());
        var now = DateTimeOffset.UtcNow;
        var own = new HashSet<string>();
        if (report.Host is { } host)
        {
            snapshot.Devices.Add(new("host")
            {
                IsWhole = true, Name = AgentRequest.Clean(host.Name),
                Kind = host.Form switch { HostForm.Server => DeviceKind.Server, HostForm.Computer => DeviceKind.Computer, HostForm.VirtualMachine => DeviceKind.VirtualMachine, _ => null },
                Manufacturer = AgentRequest.Clean(host.Manufacturer), Model = AgentRequest.Clean(host.Model), SerialNumber = AgentRequest.Clean(host.SerialNumber), SystemId = host.SystemId, Software = AgentRequest.Clean(host.Software),
                Hardware = host.Processor is null && host.MemoryBytes is null && host.Disks.Count == 0 ? null : new(AgentRequest.Clean(host.Processor), host.Cores, host.MemoryBytes is > 0 ? host.MemoryBytes : null,
                    [.. Some(host.Disks).Take(MaxDisks).Select(d => new DiskFact(AgentRequest.Clean(d.Name) ?? "Disk", AgentRequest.Clean(d.Model), AgentRequest.Clean(d.SerialNumber), Math.Max(0, d.SizeBytes), d.IsSolidState))]),
                Interfaces = [.. Some(host.Interfaces).Take(MaxInterfaces).Select(i => new InterfaceFact(AgentRequest.Clean(i.Name))
                {
                    Mac = MacAddress.Parse(i.Mac), IsUp = i.IsUp, SpeedMbps = i.SpeedMbps is > 0 ? i.SpeedMbps : null,
                    Kind = i.Form switch { InterfaceForm.Physical => InterfaceKind.Physical, InterfaceForm.Wireless => InterfaceKind.Radio, _ => InterfaceKind.Virtual },
                    Addresses = [.. Some(i.Addresses).Take(MaxAddresses).Select(Network.ParseAddress).OfType<IPAddress>().Distinct().Select(ip => new AddressFact(ip, LastSeenAt: now))],
                    PluggedInto = [.. Some(i.Neighbours).Take(MaxNeighbours).Select(n => new NeighbourFact(AgentRequest.Clean(n.Chassis), AgentRequest.Clean(n.Port), AgentRequest.Clean(n.PortDescription), AgentRequest.Clean(n.Name)))],
                })],
            });
            own = [.. snapshot.Devices[0].Interfaces.Where(i => i.Mac is not null).Select(i => MacAddress.Format(i.Mac!))];
        }

        snapshot.Devices.AddRange(Some(report.Ups).Take(MaxUps).Select(Understand).OfType<DeviceFact>());

        var allowed = scanNetworks.Select(IPNetwork.Parse).ToList();
        foreach (var seen in (from s in Some(report.Seen).Take(MaxSeen) let mac = MacAddress.Parse(s.Mac) let ip = Network.ParseAddress(s.Ip)
                              where mac is not null && !MacAddress.IsShared(mac) && ip is not null && allowed.Exists(n => n.Contains(ip)) select (Mac: mac, Ip: ip)).GroupBy(s => MacAddress.Format(s.Mac)))
            if (!own.Contains(seen.Key))
                snapshot.Devices.Add(new(seen.Key) { Interfaces = [new((string?)null) { Mac = seen.First().Mac, Addresses = [.. seen.Select(s => s.Ip).Distinct().Take(MaxAddresses).Select(ip => new AddressFact(ip, LastSeenAt: now))] }] });
        return snapshot;
    }

    private static DeviceFact? Understand(UpsReport ups)
    {
        if (AgentRequest.Clean(ups.Id) is not { } id)
            return null;
        var (model, serial) = (AgentRequest.Clean(ups.Model), AgentRequest.Clean(ups.SerialNumber));
        // Another one behind the same name is another device, as far as its serial number tells.
        return new($"ups/{id}{(Serial.From(null, serial) is { } real ? $"/{real.Number}" : "")}")
        {
            IsWhole = true, Kind = DeviceKind.Ups, Name = AgentRequest.Clean(ups.Name) ?? model ?? "UPS", Manufacturer = AgentRequest.Clean(ups.Manufacturer), Model = model, SerialNumber = serial, Software = AgentRequest.Clean(ups.Firmware),
            Ups = new(id, ups.Power switch { UpsPower.Mains => PowerFrom.Mains, UpsPower.Battery => PowerFrom.Battery, UpsPower.Bypass => PowerFrom.Bypass, UpsPower.Off => PowerFrom.Off, _ => PowerFrom.Unknown })
            {
                IsLost = ups.IsLost, IsCharging = ups.IsCharging, IsBatteryLow = ups.IsBatteryLow, NeedsBattery = ups.NeedsBattery, IsOverloaded = ups.IsOverloaded, IsTesting = ups.IsTesting, Alarm = AgentRequest.Clean(ups.Alarm),
                Charge = ups.ChargePercent is >= 0 and <= 100 ? ups.ChargePercent : null, Load = ups.LoadPercent is >= 0 and <= 1000 ? ups.LoadPercent : null, RuntimeSeconds = ups.RuntimeSeconds is >= 0 ? ups.RuntimeSeconds : null,
                Watts = ups.Watts is >= 0 ? ups.Watts : null, RatedWatts = ups.RatedWatts is > 0 ? ups.RatedWatts : null, RatedVoltAmperes = ups.RatedVoltAmperes is > 0 ? ups.RatedVoltAmperes : null,
                InputVolts = ups.InputVolts, OutputVolts = ups.OutputVolts, BatteryVolts = ups.BatteryVolts, Temperature = ups.Temperature is > -50 and < 200 ? ups.Temperature : null,
            },
        };
    }

    /// <summary>
    /// One that can't be read at the moment, or that leaves out its serial number for once, is still the one that was there before.
    /// What it said before is kept then. One that was never read is left out: nothing is known about it, and it may be a copy of another.
    /// </summary>
    private static async Task RecogniseUpsAsync(NexusDbContext db, Guid source, Snapshot snapshot, CancellationToken ct)
    {
        if (!snapshot.Devices.Exists(d => d.Ups is not null))
            return;
        var known = (await db.Records.AsNoTracking().Where(r => r.SourceId == source && r.Key.StartsWith("ups/")).ToListAsync(ct)).OrderBy(r => r.MissingSince is not null).ThenByDescending(r => r.LastSeenAt).ToList();
        foreach (var fact in snapshot.Devices.Where(d => d.Ups is { IsLost: true } ups && !known.Exists(r => r.MissingSince is null && r.Facts.Ups?.Id == ups.Id)).ToList())
        {
            snapshot.Devices.Remove(fact);
            snapshot.Notes.Add($"The UPS {fact.Ups!.Id} is left out until it can be read.");
        }
        foreach (var (at, fact) in snapshot.Devices.Index().Where(d => d.Item.Ups is not null).ToList())
            if ((fact.Ups!.IsLost || Serial.From(null, fact.SerialNumber) is null) && known.Find(r => r.Facts.Ups?.Id == fact.Ups.Id) is { } before)
                snapshot.Devices[at] = fact.Ups.IsLost ? before.Facts with { Ups = before.Facts.Ups! with { IsLost = true } } : fact with { Key = before.Key, SerialNumber = before.Facts.SerialNumber };
    }
}
