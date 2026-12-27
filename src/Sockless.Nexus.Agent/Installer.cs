using System.Diagnostics;
using System.Runtime.Versioning;

namespace Sockless.Nexus.Agent;

/// <summary>Makes the agent a service with as few rights as it can do with.</summary>
internal static class Installer
{
    private const string Name = "sockless-nexus-agent", WindowsService = "SocklessNexusAgent";
    private const string LinuxProgram = "/usr/local/bin/" + Name, Unit = "/etc/systemd/system/" + Name + ".service";

    public static void CheckRights()
    {
        if (!Environment.IsPrivilegedProcess)
            throw new AgentException(OperatingSystem.IsWindows() ? "Run this in a terminal that was opened as administrator." : "Run this with sudo.");
        if (OperatingSystem.IsLinux() && !Directory.Exists("/run/systemd/system"))
            throw new AgentException("This system has no systemd. Start \"sockless-nexus-agent run\" in another way, with NEXUS_AGENT_DATA, NEXUS_SERVER and NEXUS_TOKEN set.");
    }

    public static void Install(AgentConfig config)
    {
        if (OperatingSystem.IsWindows())
            InstallOnWindows(config);
        else
            InstallOnLinux(config);
    }

    public static void Uninstall()
    {
        if (OperatingSystem.IsWindows())
        {
            Run("sc.exe", "stop", WindowsService);
            Run("sc.exe", "delete", WindowsService);
        }
        else
        {
            Run("systemctl", "disable", "--now", Name);
            File.Delete(Unit);
            Run("systemctl", "daemon-reload");
        }
        File.Delete(Path.Combine(AgentConfig.Folder, AgentConfig.FileName));
    }

    /// <summary>
    /// A user that only exists while it runs, without any capability. Only the first line, which hands over the credential and
    /// the serial number, runs as root, before the network is used.
    /// </summary>
    public static string UnitFile(string? lldpGroups) => $"""
        [Unit]
        Description=Sockless Nexus agent
        Documentation=https://github.com/sockless-coding/sockless-nexus
        Wants=network-online.target
        After=network-online.target

        [Service]
        Type=exec
        ExecStartPre=+{LinuxProgram} hand-over
        ExecStart={LinuxProgram} run
        Restart=always
        RestartSec=30
        DynamicUser=yes
        {(lldpGroups is null ? "# No lldpd here. Install the agent again after adding it, to see switch ports." : $"SupplementaryGroups={lldpGroups}")}
        RuntimeDirectory={Name}
        RuntimeDirectoryMode=0700
        InaccessiblePaths=-/var/log
        CapabilityBoundingSet=
        LockPersonality=yes
        MemoryDenyWriteExecute=yes
        NoNewPrivileges=yes
        PrivateDevices=yes
        PrivateTmp=yes
        ProtectClock=yes
        ProtectControlGroups=yes
        ProtectHome=yes
        ProtectKernelLogs=yes
        ProtectKernelModules=yes
        ProtectKernelTunables=yes
        ProtectSystem=strict
        RestrictAddressFamilies=AF_INET AF_INET6 AF_NETLINK AF_UNIX
        RestrictNamespaces=yes
        RestrictRealtime=yes
        SystemCallArchitectures=native
        SystemCallFilter=@system-service

        [Install]
        WantedBy=multi-user.target

        """;

    [UnsupportedOSPlatform("windows")]
    private static void InstallOnLinux(AgentConfig config)
    {
        if (Environment.ProcessPath != LinuxProgram)
        {
            // Next to it and then renamed: a running program can't be written to.
            File.Copy(Environment.ProcessPath!, LinuxProgram + ".new", overwrite: true);
            File.SetUnixFileMode(LinuxProgram + ".new", (UnixFileMode)0b111_101_101);
            File.Move(LinuxProgram + ".new", LinuxProgram, overwrite: true);
        }
        config.Save();
        var groups = File.ReadLines("/etc/group").Select(l => l.Split(':')[0]).ToHashSet();
        // On Debian and Ubuntu, only the group adm may start lldpcli. It may read logs too, which the service file rules out.
        File.WriteAllText(Unit, UnitFile(groups.Contains("_lldpd") ? "_lldpd adm" : groups.Contains("lldpd") ? "lldpd" : null));
        Must("systemctl", "daemon-reload");
        Must("systemctl", "enable", Name);
        Must("systemctl", "restart", Name);
    }

    [SupportedOSPlatform("windows")]
    private static void InstallOnWindows(AgentConfig config)
    {
        // Its own account, which has no password and no rights.
        const string Account = @"NT SERVICE\" + WindowsService;
        var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sockless Nexus Agent");
        var program = Path.Combine(folder, Name + ".exe");
        Run("sc.exe", "stop", WindowsService);
        Thread.Sleep(2000);
        Directory.CreateDirectory(folder);
        if (!program.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
            File.Copy(Environment.ProcessPath!, program, overwrite: true);
        if (Run("sc.exe", "query", WindowsService) != 0)
            Must("sc.exe", "create", WindowsService, "binPath=", $"\"{program}\" run", "start=", "delayed-auto", "obj=", Account, "DisplayName=", "Sockless Nexus agent");
        Must("sc.exe", "failure", WindowsService, "reset=", "86400", "actions=", "restart/60000");
        Directory.CreateDirectory(AgentConfig.Folder);
        Must("icacls.exe", AgentConfig.Folder, "/inheritance:r", "/grant:r", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-18:(OI)(CI)F", Account + ":(OI)(CI)R");
        config.Save();
        Must("sc.exe", "start", WindowsService);
    }

    private static void Must(string program, params string[] arguments)
    {
        if (Run(program, arguments) is var code and not 0)
            throw new AgentException($"{program} {arguments[0]} failed with code {code}.");
    }

    private static int Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
