using Microsoft.AspNetCore.Mvc.Rendering;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common;

/// <summary>What a person can choose from as the kind of a device: those that Nexus knows, and the types that an Admin added.</summary>
public sealed class KindChoices(IReadOnlyCollection<DeviceType> types)
{
    public sealed record Choice(DeviceKind? Kind, DeviceType? Type)
    {
        public bool Fits(Device device) => Type is not null ? device.TypeId == Type.Id : device.TypeId is null && device.Kind == Kind;
    }

    /// <param name="onlySmartHome">Leaves out what isn't in a smart home.</param>
    public List<SelectListItem> Options(bool onlySmartHome = false)
    {
        var (own, smart, other) = (new SelectListGroup { Name = "Your own types" }, new SelectListGroup { Name = "Smart home" }, new SelectListGroup { Name = "Other devices" });
        return
        [
            .. types.Where(t => t.IsSmartHome || !onlySmartHome).OrderBy(t => t.Name, StringComparer.CurrentCultureIgnoreCase).Select(t => new SelectListItem(t.Name, t.Id.ToString()) { Group = own }),
            .. Enum.GetValues<DeviceKind>().Where(k => k.IsSmartHome()).Select(k => new SelectListItem(k.Label(), k.ToString()) { Group = smart }),
            .. Enum.GetValues<DeviceKind>().Where(k => !k.IsSmartHome() && !onlySmartHome).Select(k => new SelectListItem(k.Label(), k.ToString()) { Group = other }),
        ];
    }

    /// <summary>Null when there is no such kind.</summary>
    public Choice? Read(string text) =>
        types.FirstOrDefault(t => t.Id.ToString() == text || t.Name.Equals(text, StringComparison.OrdinalIgnoreCase)) is { } type ? new(null, type) : BuiltIn(text) is { } kind ? new(kind, null) : null;

    /// <summary>By its name in a file or in a list.</summary>
    public static DeviceKind? BuiltIn(string text) =>
        Enum.GetValues<DeviceKind>().Cast<DeviceKind?>().FirstOrDefault(k => k!.Value.ToString().Equals(text.Replace(" ", ""), StringComparison.OrdinalIgnoreCase) || k.Value.Label().Equals(text, StringComparison.OrdinalIgnoreCase));

    public static string? ValueOf(Device device) => device.TypeId?.ToString() ?? device.Entered.Kind?.ToString();
}
