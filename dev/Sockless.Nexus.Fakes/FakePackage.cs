namespace Sockless.Nexus.Fakes;

/// <summary>An update as Proxmox VE and Proxmox Backup Server both describe it.</summary>
internal static class FakePackage
{
    public static Dictionary<string, object> Describe((string Name, string? Old, string New) update)
    {
        Dictionary<string, object> item = new() { ["Package"] = update.Name, ["Title"] = update.Name, ["Version"] = update.New, ["Origin"] = "Proxmox", ["Arch"] = "amd64", ["Priority"] = "optional", ["Section"] = "admin", ["Description"] = "Made up" };
        if (update.Old is not null)
            item["OldVersion"] = update.Old;
        return item;
    }
}
