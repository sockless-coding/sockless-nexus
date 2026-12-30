using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.HomeAssistant;

namespace Sockless.Nexus.Features.SmartHome;

/// <summary>What Home Assistant could switch, and which device each is, for the pages where an Admin chooses.</summary>
public sealed class SwitchChoices(NexusDbContext db, SecretVault vault)
{
    /// <param name="Reason">How it is known that it is this device.</param>
    public sealed record Match(Device Device, string Reason);

    /// <summary>The ones where changes are allowed. Without that, nothing can be switched anyway.</summary>
    public Task<List<Source>> SourcesAsync(CancellationToken ct) =>
        db.Sources.AsNoTracking().Where(s => s.Kind == SourceKind.HomeAssistant && s.Enabled && s.ChangesEnabled).OrderBy(s => s.Name).ToListAsync(ct);

    /// <summary>Asks Home Assistant now, because nothing of what it controls is stored.</summary>
    /// <exception cref="Common.Collection.SourceException" />
    public async Task<List<HomeSwitch>> ListAsync(Source source, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(40));
        try
        {
            return await HomeAssistantSwitches.ListAsync(new(source.Address, vault.Reveal(source.Fields), source.Pin), limit.Token);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new Common.Collection.SourceException("It did not answer in time.", e);
        }
    }

    /// <summary>
    /// By an address that belongs to one device only, and never by a name. A device that isn't in the smart home, such as a network
    /// switch, is never one.
    /// </summary>
    public static Match? Find(HomeSwitch item, Guid source, IReadOnlyCollection<Device> devices, IReadOnlyCollection<SourceRecord> records)
    {
        List<(Guid Id, string Reason)> found =
        [
            .. records.Where(r => item.Zigbee is not null && r.Facts.Zigbee?.Address == item.Zigbee && r.DeviceId is not null).Select(r => (r.DeviceId!.Value, "Same Zigbee address")),
            .. records.Where(r => item.Matter is not null && r.SourceId == source && r.Key == item.Matter && r.DeviceId is not null).Select(r => (r.DeviceId!.Value, "Same Matter device")),
            .. devices.Where(d => d.Interfaces.Exists(i => i.Mac is { } mac && item.Macs.Contains(mac))).Select(d => (d.Id, "Same MAC address")),
        ];
        return found.DistinctBy(f => f.Id).ToList() is [var only] && devices.FirstOrDefault(d => d.Id == only.Id) is { } device && Fits(device) ? new(device, only.Reason) : null;
    }

    /// <summary>One without a kind gets it by being chosen.</summary>
    public static bool Fits(Device device) => device is { Status: not DeviceStatus.Retired, IsTransient: false } && (device.IsSmartHome || device is { Kind: DeviceKind.Other, TypeId: null });

    /// <summary>The device has to be tracked.</summary>
    public static void SetKind(Device device, HomeSwitch item)
    {
        if (!device.IsSmartHome)
            device.Choose(item.IsLight ? DeviceKind.Light : DeviceKind.SmartPlug, null);
        device.NewSince = null;
    }
}
