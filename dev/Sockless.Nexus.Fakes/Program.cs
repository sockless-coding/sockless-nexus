namespace Sockless.Nexus.Fakes;

/// <summary>A small made-up lab, to try Nexus without touching a real one: dotnet run --project dev/Sockless.Nexus.Fakes</summary>
public static class Lab
{
    public static async Task Main()
    {
        var proxmox = new FakeProxmox { Cluster = "homelab" };
        proxmox.Nodes["pve2"] = "192.0.2.6";
        proxmox.Guests.AddRange([new(100, "web") { Ip = "192.0.2.20" }, new(101, "database") { Ip = "192.0.2.21" }, new(102, "build") { Node = "pve2", Status = "stopped" }, new(103, "dns") { Type = "lxc", Node = "pve2", Ip = "192.0.2.53" }]);
        proxmox.Updates.AddRange([("pve-manager", "9.2.31", "9.3.1"), ("proxmox-kernel-7.0", null, "7.0.2-1"), ("zlib1g", "1:1.3.1-1", "1:1.3.1-2")]);
        await proxmox.StartAsync(18006);
        Console.WriteLine($"Proxmox VE   {proxmox.Address}   token {FakeProxmox.Token}   secret {FakeProxmox.Secret}   for changes {FakeProxmox.ChangeToken}   {FakeProxmox.ChangeSecret}");

        var unifi = new FakeUniFi { SwitchIp = "127.0.0.1" };
        await unifi.StartAsync(18443);
        Console.WriteLine($"UniFi        {unifi.Address}   key {FakeUniFi.Key}");

        Console.WriteLine("Its switch   docker build -t fake-unifi-switch dev/fake-unifi-switch, then docker run -p 127.0.0.1:161:161/udp fake-unifi-switch   SNMP user nexus, password made-up-password");

        Console.WriteLine("Juniper EX   docker build -t fake-junos dev/fake-junos, then docker run -p 127.0.0.1:18830:830 fake-junos   user nexus, with the key that Nexus shows");

        var tpLink = new FakeTpLink();
        await tpLink.StartAsync(18080);
        Console.WriteLine($"TP-Link      {tpLink.Address}   user {FakeTpLink.User}, password {FakeTpLink.Password}");

        Console.WriteLine("SNMP switch  docker build -t fake-snmp-switch -f dev/fake-unifi-switch/Dockerfile.other dev/fake-unifi-switch, then docker run -p 127.0.0.1:18161:161/udp fake-snmp-switch   user nexus, password made-up-password");

        Console.WriteLine("QNAP         docker build -t fake-qnap -f dev/fake-unifi-switch/Dockerfile.qnap dev/fake-unifi-switch, then docker run -p 127.0.0.1:18162:161/udp fake-qnap   user nexus, both passwords made-up-password, with DES");

        var (gate, port) = (new FakeGate(), new FakePort());
        await gate.StartAsync(18444);
        await port.StartAsync(18445);
        Console.WriteLine($"Gate         {gate.Address}   token {FakeGate.Token}");
        Console.WriteLine($"Port         {port.Address}   token {FakePort.Token}");

        var home = new FakeHomeAssistant();
        await home.StartAsync(18123);
        Console.WriteLine($"Home Assist. {home.Address}   token {FakeHomeAssistant.Token}");

        var (zigbee, slzb) = (new FakeZigbee2Mqtt { Takes = TimeSpan.FromSeconds(8) }, new FakeSlzb());
        await zigbee.StartAsync(18082);
        await slzb.StartAsync(18081);
        Console.WriteLine($"Zigbee2MQTT  {zigbee.Address}   token {FakeZigbee2Mqtt.Token}");
        Console.WriteLine($"SLZB         {slzb.Address}   user {FakeSlzb.User}, password {FakeSlzb.Password}");

        var meter = new FakeSmartMeter();
        meter.Start(18023);
        Console.WriteLine($"Smart meter  {meter.Address}");

        var server = new FakeRedfish();
        await server.StartAsync(18446);
        Console.WriteLine($"Server BMC   {server.Address}   user {FakeRedfish.User}, password {FakeRedfish.Password}");

        var (amt, plainAmt) = (new FakeAmt(), new FakeAmt { IsEncrypted = false });
        await amt.StartAsync(16993);
        await plainAmt.StartAsync(16992);
        Console.WriteLine($"Intel AMT    {amt.Address}   or without HTTPS {plainAmt.Address}   user {FakeAmt.User}, password {FakeAmt.Password}");

        var pbs = new FakeProxmoxBackup();
        var now = DateTimeOffset.UtcNow;
        pbs.Stores["main"].AddRange([new("vm", "100", now.AddHours(-8), Verified: "ok", Comment: "web"), new("vm", "101", now.AddDays(-20), Comment: "database"), new("host", "laptop", now.AddDays(-1))]);
        pbs.Updates.Add(("proxmox-backup-server", "4.1.2-1", "4.2.0-1"));
        await pbs.StartAsync(18007);
        Console.WriteLine($"Backup Serv. {pbs.Address}   token {FakeProxmoxBackup.Token}   secret {FakeProxmoxBackup.Secret}");

        var veeam = new FakeVeeam();
        veeam.Objects.Add(new("files") { Points = { (now.AddHours(-10), false, false, "Clean") } });
        await veeam.StartAsync(19419);
        Console.WriteLine($"Veeam        {veeam.Address}   user {FakeVeeam.User}, password {FakeVeeam.Password}");

        var model = new FakeModel { Takes = TimeSpan.FromSeconds(4) };
        await model.StartAsync(18447);
        Console.WriteLine($"Model        {model.Address}   model {FakeModel.Name}, key {FakeModel.Key}");

        await Task.Delay(Timeout.Infinite);
    }
}
