using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;
using Sockless.Nexus.Integrations.Qnap;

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

    [Fact]
    public async Task DES_is_only_used_when_an_Admin_chose_it()
    {
        Assert.Single((await CollectAsync("nexusaes", "another-made-up-one", des: false)).Devices);
        await Assert.ThrowsAnyAsync<SourceException>(() => CollectAsync(des: false));
        await Assert.ThrowsAnyAsync<SourceException>(() => CollectAsync(encryption: "a-wrong-password"));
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
