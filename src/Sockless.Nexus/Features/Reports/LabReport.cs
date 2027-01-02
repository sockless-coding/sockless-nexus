using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using static Sockless.Nexus.Features.Reports.ReportParts;

namespace Sockless.Nexus.Features.Reports;

/// <summary>How the lab is put together, for on paper. What is needed first when everything is down comes first.</summary>
public sealed class LabReport(NexusDbContext db, OutageReader outages)
{
    /// <summary>On paper nobody can look up the rest.</summary>
    private const int MaxRows = 1000;

    /// <summary>The caller saves it.</summary>
    public async Task<Report> MakeAsync(DateTimeOffset now, string? by, CancellationToken ct)
    {
        var read = await outages.ReadAsync(ct);
        var devices = read.Network.Devices;
        List<Device> used = [.. devices.Values.Where(d => d is { Status: DeviceStatus.Active, IsTransient: false } && !read.Stopped.Contains(d.Id)).OrderBy(d => Labels.SortKey(d.Name), StringComparer.Ordinal)];
        var places = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct));

        var order = ShutdownOrder.Of(used);
        List<ReportRow> steps = [.. order.Select((step, i) => new ReportRow($"Step {i + 1}", string.Join(", ", step.Select(d => d.Name)), null))];
        var nexus = read.Nexus.Select(devices.GetValueOrDefault).OfType<Device>().Select(d => d.Name).ToList();

        var networks = (await db.Networks.AsNoTracking().ToListAsync(ct)).OrderBy(n => n.VlanId ?? 0).ThenBy(n => Labels.SortKey(n.Name), StringComparer.Ordinal).Select(n => new ReportRow(n.Name, Parts(
            n.Prefix?.ToString(), n.VlanId is { } vlan ? $"VLAN {vlan}" : null, n.Gateway is { } gateway ? $"gateway {gateway}" : null), null) { Link = $"/networks/{n.Id}" });

        // Lamps and sensors without an address are many, and nobody needs them on paper.
        var known = used.Select(d => (Device: d, Addresses: d.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip).Distinct().OrderBy(a => a.AddressFamily).ThenBy(Network.SortKey).ToList())).Where(x => !x.Device.IsSmartHome || x.Addresses.Count > 0)
            .Select(x => Row(x.Device, Parts(x.Device.KindName, x.Device.Model, x.Addresses.Count > 0 ? Some(x.Addresses.Select(a => a.ToString()), 4) : null,
                x.Device.HostId is { } host && devices.TryGetValue(host, out var on) ? $"runs on {on.Name}" : null, places.Path(x.Device.LocationId) is { } path ? $"in {path}" : null)));

        var racks = from rack in (await db.Racks.AsNoTracking().Include(r => r.Items).ToListAsync(ct)).OrderBy(r => Labels.SortKey(r.Name), StringComparer.Ordinal)
                    from item in rack.Items.OrderBy(i => i.Unit == 0).ThenByDescending(i => rack.BottomOf(i.Place))
                    let device = item.DeviceId is { } id ? devices.GetValueOrDefault(id) : null
                    select new ReportRow(device?.Name ?? item.Label ?? "Something without a name", Parts(rack.Name, item.Unit == 0 ? "in none of its units" : item.Height == 1 ? $"unit {item.Unit}" : $"units {item.Unit} to {item.Last}",
                        item.Unit > 0 && item.Face == RackFace.Rear ? "at the rear" : null, places.Path(rack.LocationId) is { } path ? $"in {path}" : null), null) { DeviceId = device?.Id, Link = device is null ? $"/racks/{rack.Id}" : null };

        var wires = from connection in read.Network.Topology.Connections
                    where !connection.IsWireless && devices.TryGetValue(connection.Device.DeviceId, out var a) && devices.TryGetValue(connection.Uplink.DeviceId, out var b) && IsUsed(a) && IsUsed(b)
                    let device = devices[connection.Device.DeviceId]
                    let uplink = devices[connection.Uplink.DeviceId]
                    orderby Labels.SortKey(uplink.Name), Labels.SortKey(PortOf(uplink, connection.Uplink) ?? ""), Labels.SortKey(device.Name)
                    select Row(device, $"{(connection.IsDirect ? "To" : "Somewhere behind")} {uplink.Name}{(PortOf(uplink, connection.Uplink) is { } to ? $", {(to.StartsWith("port", StringComparison.OrdinalIgnoreCase) ? "" : "port ")}{to}" : "")}{(PortOf(device, connection.Device) is { } from ? $". On its side: {from}" : "")}.");

        var power = from cable in read.Cables
                    where cable.Kind == CableKind.Power && devices.TryGetValue(cable.FromId, out var a) && devices.TryGetValue(cable.ToId, out var b) && IsUsed(a) && IsUsed(b)
                    orderby Labels.SortKey(devices[cable.ToId].Name), Labels.SortKey(cable.Socket ?? ""), Labels.SortKey(devices[cable.FromId].Name)
                    select Row(devices[cable.FromId], $"From {devices[cable.ToId].Name}{(cable.Socket is { } socket ? $", socket {socket}" : "")}.");

        return new()
        {
            Kind = ReportKind.Lab, From = now, To = now, MadeAt = now, By = by,
            Sections =
            [
                Now("order", "Order to shut down", "Nexus knows nothing that a person shuts down.", steps, order.Sum(s => s.Count), MaxRows) with
                {
                    Note = "Start up in the opposite order, and turn switches on first and off last. Nexus doesn't know which machines use the storage or the services of another, so check that order once yourself." +
                        (nexus.Count > 0 ? $" Nexus runs on {string.Join(", ", nexus)}." : ""),
                },
                List("weak", "What depends on what", "Nothing depends on anything, as far as Nexus knows.", read.WeakPoints(ct).Select(w => Row(w.Device, RiskReport.Loses(w, 12)))) with
                    { Note = read.KnowsPower ? null : "No power cables have been entered, so power is not in here." },
                List("networks", "Networks", "None are known.", networks),
                List("devices", "Devices and their addresses", "None are known.", known) with { Note = "Without lights, sensors and the like that have no address, and without phones that make up theirs." },
                List("racks", "What is in the racks", "Nothing was put in a rack.", racks),
                List("wires", "What is plugged in where", "Nexus knows of no cables between devices.", wires) with { Note = "Entered by people, or worked out from what switches and controllers say. Wi-Fi is left out." },
                List("power", "What gets its power from what", "No power cables have been entered.", power),
            ],
        };

        static bool IsUsed(Device device) => device is { Status: not DeviceStatus.Retired, IsTransient: false };
        static string? PortOf(Device device, LinkEnd end) => device.Interfaces.Find(i => i.Id == end.InterfaceId)?.Name.OrNull();
        static ReportRow Row(Device device, string text) => new(device.Name, text, null) { DeviceId = device.Id };
        static string Parts(params string?[] parts) => Labels.Sentence(string.Join(", ", parts.Where(p => !string.IsNullOrEmpty(p))));
        static ReportSection List(string id, string title, string empty, IEnumerable<ReportRow> rows)
        {
            var all = rows.ToList();
            return Now(id, title, empty, all, all.Count, MaxRows);
        }
    }
}
