using System.Globalization;
using System.Net.NetworkInformation;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.EntityFrameworkCore;
using Sockless.Nexus.Common;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Features.Devices;

[Authorize(Capabilities.EditInventory)]
public sealed class ImportDevicesModel(NexusDbContext db) : PageModel
{
    private const int MaxBytes = 5 * 1024 * 1024, MaxErrors = 20;

    public void OnGet() { }

    public async Task<IActionResult> OnPostAsync(IFormFile? file, CancellationToken ct)
    {
        if (file is not { Length: > 0 and <= MaxBytes })
        {
            ModelState.AddModelError("", "Choose a CSV file of at most 5 MB.");
            return Page();
        }

        using var reader = new StreamReader(file.OpenReadStream());
        var rows = Csv.Read(await reader.ReadToEndAsync(ct));
        var tree = new LocationTree(await db.Locations.AsNoTracking().ToListAsync(ct));
        var kinds = new KindChoices(await db.DeviceTypes.ToListAsync(ct));
        HashSet<PhysicalAddress> taken = [.. await db.Interfaces.Where(i => i.Mac != null).Select(i => i.Mac!).ToListAsync(ct)];
        List<string> errors = [];
        List<Device> devices = [];
        var columns = rows.Count == 0 ? [] : rows[0].Select(c => c.ToLowerInvariant()).ToList();
        if (!columns.Contains("name"))
            errors.Add("The first line has no column \"name\".");
        else if (rows.Count == 1)
            errors.Add("There are no lines below the first one.");
        else
            for (var i = 1; i < rows.Count; i++)
                devices.Add(Parse(rows[i], $"Device {i}"));

        if (errors.Count > 0)
        {
            foreach (var error in errors.Take(MaxErrors))
                ModelState.AddModelError("", error);
            if (errors.Count > MaxErrors)
                ModelState.AddModelError("", $"And {errors.Count - MaxErrors} more.");
            return Page();
        }

        db.Devices.AddRange(devices);
        db.Record(User, "devices.imported", file.FileName, null, new { Count = devices.Count, Names = devices.Select(d => d.Name).Take(200) });
        await db.SaveChangesAsync(ct);
        this.Notify($"{devices.Count} devices were added.");
        return Redirect("/devices");

        Device Parse(string[] row, string line)
        {
            string? Value(string column) => columns.IndexOf(column) is var at and >= 0 && at < row.Length ? row[at].OrNull() : null;
            void Wrong(string problem) => errors.Add($"{line}{(Value("name") is { } name ? $" ({name})" : "")}: {problem}");

            var device = new Device { Owner = Value("owner"), Notes = Value("notes"), Tags = EditDeviceModel.ParseTags(Value("tags")), PurchasedOn = Date("purchased"), WarrantyEndsOn = Date("warranty"), SupportEndsOn = Date("support") };
            (device.Entered.Name, device.Entered.Manufacturer, device.Entered.Model) = (Value("name"), Value("manufacturer"), Value("model"));
            (device.Entered.SerialNumber, device.Entered.Software) = (Value("serial"), Value("software"));
            if (device.Entered.Name is null)
                Wrong("it has no name.");
            if (Value("kind") is { } kind)
                if (kinds.Read(kind) is { } choice)
                    device.Choose(choice.Kind, choice.Type);
                else
                    Wrong($"\"{kind}\" is not one of {string.Join(", ", Enum.GetNames<DeviceKind>())}, or a type of your own.");
            if (Value("status") is { } status)
                device.Status = Choice<DeviceStatus>(status) ?? default;
            if (Value("location") is { } path)
                if (tree.Nodes.Find(n => n.Path.Equals(path, StringComparison.OrdinalIgnoreCase)) is { } node)
                    device.LocationId = node.Location.Id;
                else
                    Wrong($"there is no location \"{path}\".");

            foreach (var text in Words("phases"))
                if (text.ToUpperInvariant() is "L1" or "L2" or "L3")
                    device.Phases |= Enum.Parse<Phases>(text, ignoreCase: true);
                else
                    Wrong($"\"{text}\" is not a phase. Write L1, L2 or L3, or several of them.");

            foreach (var text in Words("mac"))
                if (MacAddress.Parse(text) is not { } mac)
                    Wrong($"\"{text}\" is not a MAC address.");
                else if (!taken.Add(mac))
                    Wrong($"another device already has {text}.");
                else
                    device.Interfaces.Add(new() { DeviceId = device.Id, Name = $"Interface {device.Interfaces.Count + 1}", Mac = mac });
            foreach (var text in Words("addresses"))
                if (Network.ParseAddress(text) is not { } ip)
                    Wrong($"\"{text}\" is not an IP address.");
                else
                {
                    if (device.Interfaces.Count == 0)
                        device.Interfaces.Add(new() { DeviceId = device.Id, Name = "Interface 1" });
                    device.Interfaces[0].Addresses.Add(new() { InterfaceId = device.Interfaces[0].Id, Ip = ip, Assignment = Assignment.Static });
                }
            return device;

            string[] Words(string column) => (Value(column) ?? "").Split([' ', ',', ';'], StringSplitOptions.RemoveEmptyEntries);

            T? Choice<T>(string text) where T : struct, Enum
            {
                if (Enum.TryParse<T>(text.Replace(" ", ""), ignoreCase: true, out var value) && Enum.IsDefined(value))
                    return value;
                Wrong($"\"{text}\" is not one of {string.Join(", ", Enum.GetNames<T>())}.");
                return null;
            }

            DateOnly? Date(string column)
            {
                if (Value(column) is not { } text)
                    return null;
                if (DateOnly.TryParseExact(text, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
                    return date;
                Wrong($"write the date \"{text}\" as 2025-01-31.");
                return null;
            }
        }
    }
}
