using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Sockless.Nexus.Common.Collection;

[assembly: AssemblyFixture(typeof(Sockless.Nexus.Tests.PfSenseFixture))]

namespace Sockless.Nexus.Tests;

/// <summary>pfSense's own PHP code behind SSH, see dev/fake-pfsense. Images are built once, containers are made for each test.</summary>
public sealed class PfSenseFixture
{
    public const string Old = "ec956d343e6cd2db69caa23ba647a19d18fdbc3a", New = "9363ac5b8651a1c7a333180425ce7719070f95f9";

    private readonly Dictionary<string, Lazy<Task<string>>> _images = new[] { Old, New }.ToDictionary(c => c, c => new Lazy<Task<string>>(async () =>
    {
        var name = $"sockless-nexus-fake-pfsense:{c[..12]}";
        var image = new ImageFromDockerfileBuilder().WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "dev/fake-pfsense").WithBuildArgument("COMMIT", c).WithName(name).WithDeleteIfExists(false).WithCleanUp(false).Build();
        await image.CreateAsync();
        return name;
    }));

    public async Task<PfSenseContainer> StartAsync(string commit)
    {
        var container = new ContainerBuilder(await _images[commit].Value).WithPortBinding(22, true).WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening")).Build();
        await container.StartAsync(TestContext.Current.CancellationToken);
        var pfsense = new PfSenseContainer(container);
        await pfsense.WriteAsync("/fake/interfaces.json", """
            {"em0":{"macaddr":"00:00:5e:00:53:f0","addrs":[{"addr":"198.51.100.20","subnetbits":24}],"addrs6":[]},
             "em1":{"macaddr":"00:00:5e:00:53:f1","addrs":[{"addr":"192.0.2.1","subnetbits":25}],"addrs6":[]},
             "em1.20":{"macaddr":"00:00:5e:00:53:f1","addrs":[{"addr":"192.0.2.129","subnetbits":25}],"addrs6":[]}}
            """);
        await pfsense.WriteAsync("/fake/arp.json", """
            {"__version":"1","arp":{"arp-cache":[
              {"hostname":"?","ip-address":"192.0.2.1","mac-address":"00:00:5e:00:53:f1","interface":"em1","permanent":true,"type":"ethernet"},
              {"hostname":"?","ip-address":"192.0.2.10","mac-address":"00:00:5e:00:53:01","interface":"em1","expires":1100,"type":"ethernet"},
              {"hostname":"?","ip-address":"192.0.2.51","mac-address":"00:00:5e:00:53:02","interface":"em1","expires":1100,"type":"ethernet"},
              {"hostname":"?","ip-address":"192.0.2.150","mac-address":"02:00:00:00:00:77","interface":"em1.20","expires":1100,"type":"ethernet"},
              {"hostname":"?","ip-address":"192.0.2.52","incomplete":true,"interface":"em1"}]}}
            """);
        await pfsense.WriteAsync("/var/dhcpd/var/db/dhcpd.leases", """
            lease 192.0.2.51 {
              starts 1 2026/12/21 10:00:00;
              ends 1 2099/12/21 12:00:00;
              binding state active;
              hardware ethernet 00:00:5e:00:53:02;
              client-hostname "laptop";
            }
            lease 192.0.2.60 {
              starts 1 2026/11/01 10:00:00;
              ends 1 2026/11/01 12:00:00;
              binding state free;
              hardware ethernet 00:00:5e:00:53:03;
              client-hostname "long-gone";
            }
            """);
        return pfsense;
    }
}

public sealed class PfSenseContainer(IContainer container) : IAsyncDisposable
{
    public string Address => $"ssh://{container.Hostname}:{container.GetMappedPublicPort(22)}/";

    public async Task WriteAsync(string path, string text)
    {
        await container.CopyAsync(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n") + "\n"), path, ct: TestContext.Current.CancellationToken);
    }

    public async Task<string> RunAsync(string command)
    {
        var result = await container.ExecAsync(["sh", "-c", command], TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.Stderr + result.Stdout);
        return result.Stdout;
    }

    public async Task AllowAsync(string user, string publicLine)
    {
        await WriteAsync($"/home/{user}/.ssh/authorized_keys", publicLine);
        await RunAsync($"chown -R {user}: /home/{user}/.ssh && chmod 600 /home/{user}/.ssh/authorized_keys");
    }

    /// <summary>A connection that works, with a key of its own.</summary>
    public async Task<SourceConnection> ConnectionAsync(string user = "nexus")
    {
        var key = SshKey.Create();
        await AllowAsync(user, SshKey.PublicLine(key));
        var connection = new SourceConnection(Address, new Dictionary<string, string> { ["user"] = user, [SshKey.Field] = key }, null);
        var unknown = await Assert.ThrowsAsync<UntrustedSourceException>(() => PinnedSsh.ConnectAsync(connection, false, TestContext.Current.CancellationToken));
        return connection with { Pin = unknown.Fingerprint };
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();
}
