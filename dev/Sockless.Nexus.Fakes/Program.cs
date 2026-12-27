namespace Sockless.Nexus.Fakes;

/// <summary>A small made-up lab, to try Nexus without touching a real one: dotnet run --project dev/Sockless.Nexus.Fakes</summary>
public static class Lab
{
    public static async Task Main()
    {
        var proxmox = new FakeProxmox();
        proxmox.Nodes["pve2"] = "192.0.2.6";
        proxmox.Guests.AddRange([new(100, "web") { Ip = "192.0.2.20" }, new(101, "database") { Ip = "192.0.2.21" }, new(102, "build") { Node = "pve2", Status = "stopped" }, new(103, "dns") { Type = "lxc", Node = "pve2", Ip = "192.0.2.53" }]);
        await proxmox.StartAsync(18006);
        Console.WriteLine($"Proxmox VE   {proxmox.Address}   token {FakeProxmox.Token}   secret {FakeProxmox.Secret}");

        await Task.Delay(Timeout.Infinite);
    }
}
