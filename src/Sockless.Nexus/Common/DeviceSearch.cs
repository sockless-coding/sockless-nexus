using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

public static class DeviceSearch
{
    /// <summary>Every word has to be found somewhere. MAC addresses match in any notation.</summary>
    public static bool Matches(Device device, string? query) =>
        (query ?? "").Split(' ', StringSplitOptions.RemoveEmptyEntries).All(word =>
        {
            var mac = MacAddress.Parse(word);
            return ((string?[])[device.Name, device.Manufacturer, device.Model, device.SerialNumber, device.Software, device.Owner, device.Type?.Name, .. device.Tags,
                    .. device.Interfaces.SelectMany(i => i.Addresses).Select(a => a.Ip.ToString()),
                    .. device.Interfaces.SelectMany(i => (string?[])[i.Mac is null ? null : MacAddress.Format(i.Mac), Manufacturers.Find(i.Mac)])])
                .Any(text => text?.Contains(word, StringComparison.CurrentCultureIgnoreCase) == true)
                || (mac is not null && device.Interfaces.Any(i => mac.Equals(i.Mac)));
        });
}
