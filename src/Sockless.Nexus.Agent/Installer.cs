using System.Diagnostics;
using System.Runtime.Versioning;

namespace Sockless.Nexus.Agent;

/// <summary>Makes the agent a service with as few rights as it can do with.</summary>
internal static class Installer
{
    private const string Name = "sockless-nexus-agent", WindowsService = "SocklessNexusAgent";
    private const string LinuxProgram = "/usr/local/bin/" + Name, Unit = "/etc/systemd/system/" + Name + ".service";
    private const string Updater = Name + "-update", UpdateUnit = "/etc/systemd/system/" + Updater + ".service", UpdateTimer = "/etc/systemd/system/" + Updater + ".timer";
    private const string Worker = Name + "-work", WorkUnit = "/etc/systemd/system/" + Worker + ".service", WorkTimer = "/etc/systemd/system/" + Worker + ".timer";
    private const string WindowsTask = "Sockless Nexus agent update", WindowsWork = "Sockless Nexus agent work";

    /// <summary>Its own account, which has no password and no rights.</summary>
    internal const string WindowsAccount = @"NT SERVICE\" + WindowsService;

    /// <summary>Where the installed program is.</summary>
    public static string InstalledProgram => OperatingSystem.IsWindows() ? Path.Combine(AgentConfig.ProgramFolder, Name + ".exe") : LinuxProgram;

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
            Run("schtasks.exe", "/delete", "/f", "/tn", WindowsTask);
            Run("schtasks.exe", "/delete", "/f", "/tn", WindowsWork);
            VeeamReader.Remove();
            Run("sc.exe", "stop", WindowsService);
            Run("sc.exe", "delete", WindowsService);
        }
        else
        {
            Run("systemctl", "disable", "--now", Updater + ".timer");
            Run("systemctl", "disable", "--now", Worker + ".timer");
            Run("systemctl", "disable", "--now", Name);
            foreach (var file in (string[])[Unit, UpdateUnit, UpdateTimer, WorkUnit, WorkTimer])
                File.Delete(file);
            Run("systemctl", "daemon-reload");
        }
        File.Delete(Path.Combine(AgentConfig.Folder, AgentConfig.FileName));
        File.Delete(Path.Combine(AgentConfig.Folder, "work.json"));
        FailedUpdate.Forget();
    }

    /// <summary>
    /// Puts another program in the place of the installed one, and lets that install itself, because it knows best what its service
    /// needs. When it doesn't keep running, the old one comes back, and the answer is false.
    /// </summary>
    public static async Task<bool> ReplaceAsync(string program)
    {
        var (installed, old) = (InstalledProgram, InstalledProgram + ".old");
        if (OperatingSystem.IsWindows())
            File.Move(installed, old, overwrite: true); // a running program can be renamed there, but not written to
        else
            File.Copy(installed, old, overwrite: true); // so that there is a program at every moment
        try
        {
            File.Move(program, installed, overwrite: true);
            // From here on it is finished or taken back, also when this is told to stop.
            if (Run(installed, "install") == 0 && await KeepsRunningAsync())
                return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Console.Error.WriteLine(e.Message);
        }
        if (OperatingSystem.IsWindows())
        {
            Run("sc.exe", "stop", WindowsService);
            await Task.Delay(TimeSpan.FromSeconds(2), CancellationToken.None);
            if (File.Exists(installed)) // the worker may be running from it
                File.Move(installed, installed + ".failed", overwrite: true);
        }
        File.Move(old, installed, overwrite: true);
        Must(installed, "install");
        return false;
    }

    /// <summary>One that crashes at the start is waiting to be started again at one of these moments.</summary>
    private static async Task<bool> KeepsRunningAsync()
    {
        for (var i = 0; i < 4; i++)
        {
            await Task.Delay(TimeSpan.FromSeconds(5), CancellationToken.None);
            if (!IsRunning())
                return false;
        }
        return true;
    }

    private static bool IsRunning()
    {
        if (!OperatingSystem.IsWindows())
            return Run("systemctl", "is-active", "--quiet", Name) == 0;
        using var service = new System.ServiceProcess.ServiceController(WindowsService);
        return service.Status == System.ServiceProcess.ServiceControllerStatus.Running;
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
        # Such a user has no home, and without one .NET can't check a certificate.
        Environment=HOME=/run/{Name}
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

    /// <summary>
    /// The agent can't replace itself, and shouldn't be able to: it runs without rights. This runs as root, asks Nexus which version
    /// to have, and only installs what the release workflow signed.
    /// </summary>
    private const string UpdateUnitFile = $"""
        [Unit]
        Description=Sockless Nexus agent update
        Documentation=https://github.com/sockless-coding/sockless-nexus
        Wants=network-online.target
        After=network-online.target

        [Service]
        Type=oneshot
        ExecStart={LinuxProgram} update
        TimeoutStartSec=30min
        PrivateTmp=yes
        ProtectHome=yes

        """;

    private const string UpdateTimerFile = """
        [Unit]
        Description=Sockless Nexus agent update, every hour

        [Timer]
        OnCalendar=hourly
        RandomizedDelaySec=30min

        [Install]
        WantedBy=timers.target

        """;

    /// <summary>
    /// Runs as root and without a cage, because the scripts of packages run in it. It takes no commands: see WorkOrder. Without a limit
    /// to its time, and not stopped with the agent, for half an update is worse than a slow one.
    /// </summary>
    private const string WorkUnitFile = $"""
        [Unit]
        Description=Sockless Nexus agent, software
        Documentation=https://github.com/sockless-coding/sockless-nexus
        Wants=network-online.target
        After=network-online.target

        [Service]
        Type=oneshot
        ExecStart={LinuxProgram} work
        TimeoutStartSec=infinity
        KillMode=process
        LogLevelMax=notice

        """;

    private const string WorkTimerFile = """
        [Unit]
        Description=Sockless Nexus agent, asks every minute whether software has to change

        [Timer]
        OnActiveSec=1min
        OnUnitInactiveSec=1min
        AccuracySec=10s

        [Install]
        WantedBy=timers.target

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
        File.WriteAllText(UpdateUnit, UpdateUnitFile);
        File.WriteAllText(UpdateTimer, UpdateTimerFile);
        File.WriteAllText(WorkUnit, WorkUnitFile);
        File.WriteAllText(WorkTimer, WorkTimerFile);
        Must("systemctl", "daemon-reload");
        Must("systemctl", "enable", Name);
        Must("systemctl", "restart", Name);
        Must("systemctl", "enable", "--now", Updater + ".timer");
        Must("systemctl", "enable", "--now", Worker + ".timer");
    }

    [SupportedOSPlatform("windows")]
    private static void InstallOnWindows(AgentConfig config)
    {
        var program = InstalledProgram;
        Run("sc.exe", "stop", WindowsService);
        Thread.Sleep(2000);
        Directory.CreateDirectory(AgentConfig.ProgramFolder);
        if (!program.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase))
        {
            if (File.Exists(program)) // the worker may be running from it, and then it can be renamed but not written to
                File.Move(program, program + ".old", overwrite: true);
            File.Copy(Environment.ProcessPath!, program, overwrite: true);
        }
        if (Run("sc.exe", "query", WindowsService) != 0)
            Must("sc.exe", "create", WindowsService, "binPath=", $"\"{program}\" run", "start=", "delayed-auto", "obj=", WindowsAccount, "DisplayName=", "Sockless Nexus agent");
        Must("sc.exe", "failure", WindowsService, "reset=", "86400", "actions=", "restart/60000");
        Directory.CreateDirectory(AgentConfig.Folder);
        Must("icacls.exe", AgentConfig.Folder, "/inheritance:r", "/grant:r", "*S-1-5-32-544:(OI)(CI)F", "*S-1-5-18:(OI)(CI)F", WindowsAccount + ":(OI)(CI)R");
        config.Save();
        Must("sc.exe", "start", WindowsService);
        // Not by the service, for it has no rights. Windows starts this every hour, with all of them.
        Must("schtasks.exe", "/create", "/f", "/tn", WindowsTask, "/tr", $"\"{program}\" update", "/sc", "hourly", "/ru", "SYSTEM");
        Must("schtasks.exe", "/create", "/f", "/tn", WindowsWork, "/tr", $"\"{program}\" work", "/sc", "minute", "/mo", "2", "/ru", "SYSTEM");
    }

    internal static void Must(string program, params string[] arguments)
    {
        if (Run(program, arguments) is var code and not 0)
            throw new AgentException($"{program} {arguments[0]} failed with code {code}.");
    }

    internal static int Run(string program, params string[] arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(program, arguments) { RedirectStandardOutput = true })!;
        process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }
}
