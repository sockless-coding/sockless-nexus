using System.Text;
using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Integrations.Juniper;

[assembly: AssemblyFixture(typeof(Sockless.Nexus.Tests.JunosFixture))]

namespace Sockless.Nexus.Tests;

/// <summary>A NETCONF server with nothing but old encryption, see dev/fake-junos.</summary>
public sealed class JunosFixture
{
    private readonly Lazy<Task<string>> _image = new(async () =>
    {
        const string name = "sockless-nexus-fake-junos:tests";
        await new ImageFromDockerfileBuilder().WithDockerfileDirectory(CommonDirectoryPath.GetSolutionDirectory(), "dev/fake-junos").WithName(name).WithDeleteIfExists(false).WithCleanUp(false).Build().CreateAsync();
        return name;
    });

    public async Task<JunosContainer> StartAsync()
    {
        var container = new ContainerBuilder(await _image.Value).WithPortBinding(830, true).WithWaitStrategy(Wait.ForUnixContainer().UntilMessageIsLogged("Server listening")).Build();
        await container.StartAsync(TestContext.Current.CancellationToken);
        return new(container);
    }
}

public sealed class JunosContainer(IContainer container) : IAsyncDisposable
{
    public string Address => $"ssh://{container.Hostname}:{container.GetMappedPublicPort(830)}/";

    public Task WriteAsync(string path, string text) => container.CopyAsync(Encoding.UTF8.GetBytes(text.ReplaceLineEndings("\n") + "\n"), path, ct: TestContext.Current.CancellationToken);

    public async Task<string> RunAsync(string command)
    {
        var result = await container.ExecAsync(["sh", "-c", command], TestContext.Current.CancellationToken);
        Assert.True(result.ExitCode == 0, result.Stderr + result.Stdout);
        return result.Stdout;
    }

    public async Task AllowAsync(string publicLine)
    {
        await WriteAsync("/home/nexus/.ssh/authorized_keys", publicLine);
        await RunAsync("chown -R nexus: /home/nexus/.ssh && chmod 600 /home/nexus/.ssh/authorized_keys");
    }

    public async Task<SourceConnection> ConnectionAsync()
    {
        var key = SshKey.Create();
        await AllowAsync(SshKey.PublicLine(key));
        var connection = new SourceConnection(Address, new Dictionary<string, string> { ["user"] = "nexus", [SshKey.Field] = key, [JunosSession.OldAlgorithms] = "true" }, null);
        return connection with { Pin = (await Assert.ThrowsAsync<UntrustedSourceException>(() => JunosSession.OpenAsync(connection, TestContext.Current.CancellationToken))).Fingerprint };
    }

    public ValueTask DisposeAsync() => container.DisposeAsync();
}
