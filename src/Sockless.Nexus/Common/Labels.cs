using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Rendering;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

public static partial class Labels
{
    public static string Sentence(string text) => text == "" ? "" : char.ToUpperInvariant(text[0]) + text[1..];

    /// <summary>"AccessPoint" becomes "Access point".</summary>
    public static string Label(this Enum value) => value.ToString() switch
    {
        "Ups" => "UPS",
        "Dhcp" => "DHCP",
        "SmartHome" => "Smart home device",
        "SmartPlug" => "Smart plug or switch",
        "WiFi" => "Wi-Fi",
        "WallOutlet" => "Network outlet",
        var text => string.Concat(text[..1], WordStart().Replace(text[1..], " $0").ToLowerInvariant()),
    };

    public static List<SelectListItem> Options<T>() where T : struct, Enum => [.. Enum.GetValues<T>().Select(v => new SelectListItem(v.Label(), v.ToString()))];

    /// <summary>One or two phases, or all three. By number, because the names of several have a comma in them.</summary>
    public static List<SelectListItem> PhaseOptions() =>
        [.. ((Phases[])[Phases.L1, Phases.L2, Phases.L3, Phases.L1 | Phases.L2, Phases.L1 | Phases.L3, Phases.L2 | Phases.L3, Phases.L1 | Phases.L2 | Phases.L3]).Select(p => new SelectListItem(Name(p), $"{(int)p}"))];

    /// <summary>What a meter says about the grid, where below zero means that solar panels give more than is used.</summary>
    public static string Watts(int watts) => watts < 0 ? $"gives back {-watts} W" : $"{watts} W";

    public static string Number(decimal value) => value.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);

    public static string Name(Phases phases) => phases switch
    {
        Phases.None => "Not known",
        Phases.L1 | Phases.L2 | Phases.L3 => "L1, L2, L3 (three-phase)",
        _ => phases.ToString(),
    };

    public static string Time(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm");

    public static string Label(this LinkOrigin origin) => origin switch
    {
        LinkOrigin.Entered => "entered",
        LinkOrigin.Lldp => "seen, it says so itself",
        LinkOrigin.Controller => "seen by its controller",
        LinkOrigin.Host => "the device itself says so",
        _ => "worked out from addresses",
    };

    public static string Label(this AlertKind kind) => kind switch
    {
        AlertKind.NewDevice => "New devices",
        AlertKind.NewPrivateDevice => "New devices with a made-up address, as phones have",
        AlertKind.MissingDevice => "Devices that are missing",
        AlertKind.Source => "Sources that can't be read",
        AlertKind.Agent => "Agents that are silent",
        AlertKind.AddressConflict => "Two devices with the same address",
        AlertKind.Identity => "Another certificate or host key than the accepted one",
        AlertKind.Backup => "Backups of configurations that fail",
        AlertKind.Change => "Changes that were undone, or whose outcome nobody knows",
        AlertKind.Software => "Updates of software that went wrong",
        AlertKind.Vulnerability => "Known vulnerabilities that are being used in attacks, with an update for them",
        AlertKind.EndOfSupport => "Systems and devices whose support ends",
        AlertKind.Storage => "Disks, RAID groups, fans, power supplies and sensors of a NAS or server that fail, and volumes that are nearly full",
        AlertKind.HomeAssistant => "Problems that Home Assistant found in itself",
        AlertKind.HomeAssistantUpdate => "Updates that are waiting in Home Assistant",
        AlertKind.DeviceUpdate => "Updates that are waiting on devices without an agent",
        AlertKind.ZigbeeOffline => "Zigbee and Thread devices that are offline",
        AlertKind.Ups => "A UPS that runs on its battery, needs a new one, is overloaded or can't be read",
        AlertKind.BackupServer => "Backup jobs that fail, backups that are damaged, and stores for backups that fail or are nearly full",
        AlertKind.OldBackup => "Machines whose newest backup is too old",
        AlertKind.ZigbeeBattery => "Zigbee devices with a nearly empty battery",
        _ => "Warranties that end",
    };

    /// <summary>The icon of a kind in icons.svg.</summary>
    public static string Icon(this DeviceKind kind) => kind switch
    {
        DeviceKind.Router => "globe-alt",
        DeviceKind.Switch => "arrows-right-left",
        DeviceKind.AccessPoint => "wifi",
        DeviceKind.Server => "server",
        DeviceKind.VirtualMachine => "cube",
        DeviceKind.Container => "cube-transparent",
        DeviceKind.Computer => "computer-desktop",
        DeviceKind.Phone => "device-phone-mobile",
        DeviceKind.Printer => "printer",
        DeviceKind.Camera => "video-camera",
        DeviceKind.Storage => "circle-stack",
        DeviceKind.Ups => "battery-100",
        DeviceKind.PatchPanel or DeviceKind.WallOutlet => "squares-2x2",
        DeviceKind.PowerStrip => "battery-100",
        DeviceKind.PowerOutlet or DeviceKind.EnergyMeter => "bolt",
        DeviceKind.SmartHome => "light-bulb",
        DeviceKind.SmartHomeHub => "signal",
        DeviceKind.SmartPlug => "power",
        DeviceKind.Light => "light-bulb",
        DeviceKind.Sensor => "eye",
        DeviceKind.RemoteControl => "cursor-arrow-rays",
        DeviceKind.Thermostat => "fire",
        DeviceKind.Blind => "window",
        DeviceKind.Lock => "lock-closed",
        DeviceKind.Speaker => "speaker-wave",
        DeviceKind.Appliance => "wrench",
        _ => "cpu-chip",
    };

    public static string Speed(int mbps) => mbps >= 1000 ? $"{(mbps / 1000m).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture)} Gbit/s" : $"{mbps} Mbit/s";

    public static string Size(long bytes, bool isDisk = false)
    {
        var (step, units) = isDisk ? (1000d, "kMGTP") : (1024d, "KMGTP"); // disks are sold in powers of ten, memory in powers of two
        var (size, unit) = ((double)bytes, -1);
        while (size >= step && unit < units.Length - 1)
            (size, unit) = (size / step, unit + 1);
        return $"{size.ToString(size < 10 ? "0.#" : "0", System.Globalization.CultureInfo.InvariantCulture)} {(unit < 0 ? "" : units[unit])}B";
    }

    /// <summary>Such as "27 minutes" or "1 h 5 min". Rounded down, because it is about a battery.</summary>
    public static string Lasts(int seconds) => seconds < 60 ? "less than a minute" : seconds < 120 ? "1 minute" : seconds < 3600 ? $"{seconds / 60} minutes" : $"{seconds / 3600} h {seconds % 3600 / 60} min";

    /// <summary>Where a UPS gets its power from, with the tone of its badge.</summary>
    public static (string Tone, string Words) Power(UpsFact ups) => ups.Power switch
    {
        PowerFrom.Battery when ups.IsTesting => ("info", "Tries its battery"),
        PowerFrom.Battery => ("danger", "On battery"),
        PowerFrom.Mains => ("success", "On mains"),
        PowerFrom.Bypass => ("warning", "On bypass, without protection"),
        PowerFrom.Off => ("warning", "Gives no power"),
        _ => ("", "Not known"),
    };

    /// <summary>For sorting names the way people read them: port 2 comes before port 10.</summary>
    public static string SortKey(string name) => Digits().Replace(name, m => m.Value.PadLeft(10, '0')).ToUpperInvariant();

    /// <summary>Null for text without content, so that "nothing entered" has one meaning.</summary>
    public static string? OrNull(this string? text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();

    [GeneratedRegex("[0-9]+")]
    private static partial Regex Digits();

    [GeneratedRegex("[A-Z]")]
    private static partial Regex WordStart();
}
