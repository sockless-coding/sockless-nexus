using System.Net;
using System.Net.Sockets;
using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Qnap;
using Sockless.Nexus.Integrations.Snmp;

namespace Sockless.Nexus.Tests;

/// <summary>A NAS that net-snmp plays, see dev/fake-unifi-switch/Dockerfile.qnap.</summary>
public sealed class QnapTests : IAsyncLifetime
{
    private IContainer _nas = null!;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public async ValueTask InitializeAsync()
    {
        const string name = "sockless-nexus-fake-qnap:tests";
        await new ImageFromDockerfileBuilder().WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "dev/fake-unifi-switch").WithDockerfile("Dockerfile.qnap").WithName(name).WithDeleteIfExists(false).WithCleanUp(false).Build().CreateAsync(Ct);
        _nas = new ContainerBuilder(name).WithPortBinding("161/udp", true).WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("NET-SNMP version")).Build();
        await _nas.StartAsync(Ct);
    }

    public ValueTask DisposeAsync() => _nas.DisposeAsync();

    private Task<Snapshot> CollectAsync(string user = "nexus", string encryption = "made-up-password", bool des = true)
    {
        var fields = new Dictionary<string, string> { ["user"] = user, ["password"] = "made-up-password", ["encryption"] = encryption };
        if (des)
            fields["des"] = "true";
        return new QnapCollector().CollectAsync(new($"snmp://127.0.0.1:{_nas.GetMappedPublicPort("161/udp")}/", fields, null), Ct);
    }

    [Fact]
    public async Task Reads_the_NAS_with_its_ports_and_disks()
    {
        var snapshot = await CollectAsync();
        Assert.Empty(snapshot.Problems);
        var nas = Assert.Single(snapshot.Devices);
        Assert.Equal(("serial/EXAMPLE0030", "nas-1", "QNAP", "TS-X00", "EXAMPLE0030", "5.0.0"), (nas.Key, nas.Name, nas.Manufacturer, nas.Model, nas.SerialNumber, nas.Software));
        Assert.Equal((true, DeviceKind.Storage), (nas.IsWhole, nas.Kind));
        // Not the bridges of its containers, whose addresses are the same on many machines.
        Assert.Equal(["eth0 Physical 00:00:5e:00:53:61 True True 2500 ", "eth1 Physical 00:00:5e:00:53:62 True False  ", "eth2 Physical 00:00:5e:00:53:63 False False  ", "br0 Virtual 00:00:5e:00:53:61 True True  192.0.2.30"],
            nas.Interfaces.Select(i => $"{i.Name} {i.Kind} {MacAddress.Format(i.Mac!)} {i.IsEnabled} {i.IsUp} {i.SpeedMbps} {string.Join(' ', i.Addresses.Select(a => a.Ip))}"));
        Assert.Equal(4L << 30, nas.Hardware!.MemoryBytes);
        Assert.Equal(["Disk 1: Example EX4000 (SATA) 4000787030016", "Disk 2: Example EX4000 (SATA) 4000787030016", "Expansion unit 1, disk 1: Example EX8000 (SATA) 8001563222016"],
            nas.Hardware.Disks.Select(d => $"{d.Name}: {d.Model} {d.SizeBytes}"));
    }

    private static string Say(StateFact? state) => state is null ? "nothing" : $"{state.Text} ({state.Health})";

    [Fact]
    public async Task Reads_how_healthy_it_is()
    {
        var hardware = Assert.Single((await CollectAsync()).Devices).Hardware!;
        Assert.Equal((33, 45), (hardware.Temperature, hardware.ProcessorTemperature));
        Assert.InRange(DateTimeOffset.UtcNow - hardware.StartedAt!.Value, TimeSpan.FromHours(24), TimeSpan.FromHours(24.1));
        Assert.Equal(["Disk 1: Good (Good) 31 False", "Disk 2: Abnormal (Failed) 44 False", "Expansion unit 1, disk 1: Warning (Warning) 30 True"], hardware.Disks.Select(d => $"{d.Name}: {Say(d.State)} {d.Temperature} {d.IsSpare}"));
        Assert.Equal(["RAID group 1 RAID 1: Degraded (Warning) ", "Storage pool 1 : Ready (Good) 100", "Volume 1 DataVol1: Ready (Good) 50", "Volume 2 Media: Ready (Good) 95"],
            hardware.Storage.Select(s => $"{s.Name} {s.Detail}: {Say(s.State)} {(s.Name.StartsWith("RAID", StringComparison.Ordinal) ? null : s.UsedPercent)}"));
        // A fan that turns didn't fail, and a NAS whose only power supply failed wouldn't answer.
        Assert.Equal(["Fan 1: OK (Good) 1200", "Fan 2: Failed (Failed) 0", "Expansion unit 1, fan 1: nothing 900"], hardware.Fans.Select(f => $"{f.Name}: {Say(f.State)} {f.Rpm}"));
        Assert.Equal(["Power supply 1: nothing ", "Expansion unit 1, power supply 1: OK (Good) 41", "Expansion unit 1, power supply 2: Failed (Failed) "], hardware.PowerSupplies.Select(p => $"{p.Name}: {Say(p.State)} {p.Temperature}"));
    }

    [Theory]
    [InlineData("Not active", Health.Failed)]
    [InlineData("Rebuilding (12%)...", Health.Warning)]
    [InlineData("Synchronizing", Health.Busy)]
    [InlineData("Something new", Health.Unknown)]
    [InlineData("Not ready", Health.Failed)]
    public async Task Understands_what_it_says_about_a_volume(string text, Health health)
    {
        await RowsAsync(r => r.StartsWith(Volumes + "5.1|", StringComparison.Ordinal) ? $"{Volumes}5.1|string|{text}" : r);
        Assert.Equal(new(text, health), Assert.Single((await CollectAsync()).Devices).Hardware!.Storage.Single(s => s.Name == "Volume 1").State);
    }

    [Fact]
    public async Task A_disk_with_errors_failed_and_one_on_USB_did_not()
    {
        const string slots = ".1.3.6.1.4.1.24681.1.2.11.1.";
        await RowsAsync(r => r == slots + "4.1|integer|0" ? slots + "4.1|integer|-9" : r == ".1.3.6.1.4.1.24681.1.4.1.1.1.1.5.2.1.8.2|string|Example EX4000 (SATA)" ? r.Replace("SATA", "USB", StringComparison.Ordinal) : r);
        Assert.Equal(["Read or write errors (Failed)", "Not known (Unknown)"], Assert.Single((await CollectAsync()).Devices).Hardware!.Disks.Take(2).Select(d => Say(d.State)));

        await RowsAsync(r => r.StartsWith(".1.3.6.1.4.1.24681.1.4.1.1.1.2.", StringComparison.Ordinal) ? null : r);
        var snapshot = await CollectAsync();
        Assert.Contains("volumes", Assert.Single(snapshot.Notes));
        Assert.True(snapshot.IsComplete); // older ones don't have these tables
    }

    private const string Volumes = ".1.3.6.1.4.1.24681.1.4.1.1.1.2.3.2.1.";

    private async Task RowsAsync(Func<string, string?> change)
    {
        var rows = await File.ReadAllLinesAsync(Path.Combine(CommonDirectoryPath.GetSolutionDirectory().DirectoryPath, "dev/fake-unifi-switch/qnap.txt"), Ct);
        await _nas.CopyAsync(Encoding.UTF8.GetBytes(string.Join('\n', rows.Select(change).OfType<string>()) + "\n"), "/srv/answers.txt", ct: Ct);
    }

    [Fact]
    public async Task Waits_for_a_table_that_takes_long()
    {
        await _nas.CopyAsync(Encoding.UTF8.GetBytes(Volumes + "5|4"), "/srv/slow.txt", ct: Ct);
        Assert.Equal(2, Assert.Single((await CollectAsync()).Devices).Hardware!.Storage.Count(s => s.IsVolume));
    }

    [Fact]
    public async Task Says_where_it_stopped_when_it_answered_at_first()
    {
        await _nas.CopyAsync(Encoding.UTF8.GetBytes(Volumes + "5|600"), "/srv/slow.txt", ct: Ct);
        Assert.Contains("stopped at " + Volumes.Trim('.') + ".5", (await Assert.ThrowsAsync<SnmpSilentException>(() => CollectAsync())).Message);
    }

    [Fact]
    public async Task Says_that_it_never_answered()
    {
        using var silent = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var source = new SourceConnection($"snmp://127.0.0.1:{((IPEndPoint)silent.Client.LocalEndPoint!).Port}/", new Dictionary<string, string> { ["user"] = "nexus", ["password"] = "made-up-password", ["encryption"] = "made-up-password" }, null);
        Assert.Equal("It doesn't answer over SNMP.", (await Assert.ThrowsAsync<SnmpSilentException>(() => new QnapCollector().CollectAsync(source, Ct))).Message);
    }

    [Fact]
    public async Task DES_is_only_used_when_an_Admin_chose_it()
    {
        Assert.Single((await CollectAsync("nexusaes", "another-made-up-one", des: false)).Devices);
        Assert.DoesNotContain("stopped", (await Assert.ThrowsAnyAsync<SourceException>(() => CollectAsync(des: false))).Message);
        Assert.DoesNotContain("stopped", (await Assert.ThrowsAnyAsync<SourceException>(() => CollectAsync(encryption: "a-wrong-password"))).Message);
    }

    [Fact]
    public async Task What_it_leaves_out_never_looks_complete()
    {
        const string own = ".1.3.6.1.4.1.24681.1.4.1.1.1.1.";
        var rows = await File.ReadAllLinesAsync(Path.Combine(CommonDirectoryPath.GetSolutionDirectory().DirectoryPath, "dev/fake-unifi-switch/qnap.txt"), Ct);
        Task WithoutAsync(params string[] below) => _nas.CopyAsync(Encoding.UTF8.GetBytes(string.Join('\n', rows.Where(r => !below.Any(b => r.StartsWith(b, StringComparison.Ordinal)))) + "\n"), "/srv/answers.txt", ct: Ct);

        await WithoutAsync(own + "5.");
        Assert.Contains("disks", Assert.Single((await CollectAsync()).Problems));
        await WithoutAsync(".1.3.6.1.2.1.2.");
        Assert.Contains("ports", Assert.Single((await CollectAsync()).Problems));

        await WithoutAsync(own + "1.2.1.4.");
        Assert.Equal("serial/EXAMPLE0030", Assert.Single((await CollectAsync()).Devices).Key); // the standard table has it too
        await WithoutAsync(own + "1.2.1.4.", ".1.3.6.1.2.1.47.");
        Assert.Contains("serial number", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
        await WithoutAsync(".1.3.6.1.4.1.24681.");
        Assert.Contains("like a QNAP", (await Assert.ThrowsAsync<SourceException>(() => CollectAsync())).Message);
    }
}
