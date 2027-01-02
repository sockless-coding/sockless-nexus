using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sockless.Nexus.Agent;

/// <param name="Pin">SHA-256 of the certificate of Nexus. Null when it is valid by itself.</param>
internal sealed record AgentConfig(string Server, string? Pin, string Credential)
{
    public const string FileName = "agent.json";

    /// <summary>Set by an Admin in a container, where nothing can be installed.</summary>
    private static string? DataFolder => Environment.GetEnvironmentVariable("NEXUS_AGENT_DATA");

    /// <summary>
    /// On Windows not in ProgramData, as is usual: every user can make a folder there first, own it, and so read what is in it later.
    /// </summary>
    public static string Folder => DataFolder ?? (OperatingSystem.IsWindows() ? Path.Combine(ProgramFolder, "data") : "/etc/sockless-nexus-agent");

    /// <summary>On Windows, for the program itself.</summary>
    public static string ProgramFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Sockless Nexus Agent");

    /// <summary>On Linux, a folder only for the service. <see cref="HandOver"/> fills it, because the service can't read <see cref="Folder"/>.</summary>
    public static string? RuntimeFolder => Environment.GetEnvironmentVariable("RUNTIME_DIRECTORY");
    private static string ReadFrom => Path.Combine(RuntimeFolder ?? Folder, FileName);

    /// <summary>
    /// The start of the service, which runs as root for this moment only. Not with LoadCredential of systemd: in a container such as
    /// LXC, the file doesn't arrive.
    /// </summary>
    public static void HandOver(string folder)
    {
        using (var file = new FileStream(Path.Combine(folder, FileName), FileMode.CreateNew, FileAccess.Write)) // never through a link that is already there
            file.Write(File.ReadAllBytes(Path.Combine(Folder, FileName)));
        new LinuxHost("/").HandOverIdentity(folder);
    }

    public static AgentConfig? Load() => File.Exists(ReadFrom) ? JsonSerializer.Deserialize(File.ReadAllText(ReadFrom), AgentJson.Default.AgentConfig) : null;

    /// <summary>Readable for nobody else, from the first moment on. On Windows, the installer has limited the folder already.</summary>
    public void Save()
    {
        Directory.CreateDirectory(Folder);
        var path = Path.Combine(Folder, FileName);
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            File.Delete(path); // the rights below only count for a new file
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }
        using var file = new FileStream(path, options);
        JsonSerializer.Serialize(file, this, AgentJson.Default.AgentConfig);
    }

    /// <summary>The address of Nexus. The credential goes there, so it has to be HTTPS, except on the machine itself.</summary>
    public static string? ParseServer(string text) =>
        Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.UserInfo == "" && (uri.Scheme == "https" || (uri.Scheme == "http" && uri.IsLoopback)) ? uri.GetLeftPart(UriPartial.Authority) : null;
}

/// <summary>What only root can read, handed over by the start of the service.</summary>
internal sealed record Identity(string? SerialNumber, string? SystemId);

[JsonSerializable(typeof(AgentConfig))]
[JsonSerializable(typeof(Identity))]
[JsonSerializable(typeof(FailedUpdate))]
[JsonSerializable(typeof(FoundOnWindows))]
[JsonSerializable(typeof(UpdateAnswer))]
[JsonSerializable(typeof(StoreAnswer))]
[JsonSerializable(typeof(StoreOutcomes))]
[JsonSerializable(typeof(TroubleFacts))]
[JsonSerializable(typeof(FoundInVeeam))]
internal sealed partial class AgentJson : JsonSerializerContext;
