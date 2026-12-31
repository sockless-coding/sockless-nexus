using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text.Json;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        const string Usage = """
            sockless-nexus-agent: tells Sockless Nexus what this machine is. A part of it, apart from the
            rest, installs the version of itself that Nexus asks for. Another one changes software, shuts the machine down
            and wakes other devices, once an Admin turned that on in Nexus.

              install --server <https://…> --token <token> [--pin <fingerprint>]   enrol, and run as a service
              install                                                          the same for one that is enrolled: an update
              uninstall                                                            stop, and remove the service
              show                                                                 print what would be reported, and send nothing
              run                                                                  report until stopped (this is what the service does)
              update                                                           install the version that Nexus asks for (done every hour)
              work                                                             change software, when Nexus asks for it (done every few minutes)
              veeam --account <SERVER\name>                                    on a Veeam server: also report its backups, read as this account
              veeam --remove                                                   stop that
              version
            """;

        using var stop = new CancellationTokenSource();
        using var interrupt = PosixSignalRegistration.Create(PosixSignal.SIGINT, Stop);
        using var terminate = PosixSignalRegistration.Create(PosixSignal.SIGTERM, Stop);
        void Stop(PosixSignalContext context)
        {
            context.Cancel = true;
            stop.Cancel();
        }

        try
        {
            switch (args)
            {
                case ["install", .. var options]:
                    Installer.CheckRights();
                    // Without a token, this is an update of one that is enrolled already.
                    Installer.Install(options.Length == 0 && AgentConfig.Load() is { } enrolled ? enrolled : await EnrolAsync(Option(options, "--server"), Option(options, "--token"), Option(options, "--pin")));
                    Console.WriteLine("Done. This machine shows up in Nexus within a minute.");
                    return 0;
                case ["uninstall"]:
                    Installer.CheckRights();
                    Installer.Uninstall();
                    Console.WriteLine("Removed. Remove the agent in Nexus too.");
                    return 0;
                case ["show"]:
                    Console.WriteLine(JsonSerializer.Serialize(VeeamReader.Add(await UpsReader.OfThisMachine.AddAsync(SoftwareReader.Add(HostReader.Read(), null), stop.Token)), new ProtocolJson(new(ProtocolJson.Default.Options) { WriteIndented = true }).AgentReport));
                    return 0;
                case ["hand-over"] when AgentConfig.RuntimeFolder is { } folder:
                    AgentConfig.HandOver(folder);
                    return 0;
                case ["run"]:
                    var config = AgentConfig.Load();
                    if (config is null)
                    {
                        // A container enrols by itself the first time.
                        config = await EnrolAsync(Environment.GetEnvironmentVariable("NEXUS_SERVER"), Environment.GetEnvironmentVariable("NEXUS_TOKEN"), Environment.GetEnvironmentVariable("NEXUS_PIN"));
                        config.Save();
                    }
                    if (OperatingSystem.IsWindows() && !Environment.UserInteractive)
                        ServiceBase.Run(new AgentService(config));
                    else
                        await AgentLoop.RunAsync(config, stop.Token);
                    return 0;
                case ["update"]:
                    Installer.CheckRights();
                    Console.WriteLine(await Updater.RunAsync(stop.Token));
                    return 0;
                case ["work"]:
                    Installer.CheckRights();
                    if (await Worker.RunAsync(stop.Token) is { } did)
                        Console.WriteLine((OperatingSystem.IsWindows() ? "" : "<5>") + did); // the journal leaves out what is less than a notice
                    return 0;
                case ["veeam", "--account", var account] when OperatingSystem.IsWindows():
                    Installer.CheckRights();
                    Console.WriteLine(await VeeamReader.SetUpAsync(account, stop.Token));
                    return 0;
                case ["veeam", "--remove"] when OperatingSystem.IsWindows():
                    Installer.CheckRights();
                    VeeamReader.Remove();
                    Console.WriteLine("The agent no longer reads Veeam.");
                    return 0;
                case ["read-veeam"] when OperatingSystem.IsWindows(): // the task does this, and not as an administrator of this machine
                    return VeeamReader.LookAndKeep() is null ? 0 : 1;
                case ["version"]:
                    Console.WriteLine(HostReader.Version);
                    return 0;
                default:
                    Console.Error.WriteLine(Usage);
                    return 2;
            }
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested)
        {
            return 0;
        }
        catch (AgentException e)
        {
            Console.Error.WriteLine(e.Message);
            return 1;
        }

        static string? Option(string[] options, string name) => Array.IndexOf(options, name) is var at and >= 0 && at + 1 < options.Length ? options[at + 1] : null;

        async Task<AgentConfig> EnrolAsync(string? server, string? token, string? pin)
        {
            if (string.IsNullOrEmpty(server) || string.IsNullOrEmpty(token))
                throw new AgentException("The address of Nexus and a token are needed. An Admin gets both in Nexus, under Agents.");
            if (AgentConfig.ParseServer(server) is not { } address)
                throw new AgentException("The address of Nexus has to start with https://");
            using var client = new NexusClient(address, string.IsNullOrEmpty(pin) ? null : pin);
            var enrolled = await client.EnrolAsync(new(token, System.Net.Dns.GetHostName(), HostReader.System, HostReader.Version), stop.Token);
            return new(address, string.IsNullOrEmpty(pin) ? null : pin, enrolled.Credential);
        }
    }
}

[SupportedOSPlatform("windows")]
internal sealed class AgentService(AgentConfig config) : ServiceBase
{
    private readonly CancellationTokenSource _stop = new();
    private Task _running = Task.CompletedTask;

    protected override void OnStart(string[] args) => _running = Task.Run(() => AgentLoop.RunAsync(config, _stop.Token));

    protected override void OnStop()
    {
        _stop.Cancel();
        try
        {
            _running.Wait(TimeSpan.FromSeconds(10));
        }
        catch (AggregateException)
        {
            // stopped
        }
    }
}
