using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>
/// Installs the version that Nexus asks for. It runs apart from the agent, as root, so it trusts nobody's word: the program has to be
/// signed by the release workflow, for that version, and be newer. Whoever takes over Nexus can't run anything here with it.
/// </summary>
internal static class Updater
{
    private static readonly TimeSpan MaxDuration = TimeSpan.FromMinutes(10), RestAfterRollback = TimeSpan.FromHours(24);

    /// <summary>Empty in a program that wasn't made by the release workflow.</summary>
    private static string PublicKey { get; } = typeof(Updater).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().FirstOrDefault(a => a.Key == "UpdateKey")?.Value ?? "";

    /// <summary>What it did, for the log.</summary>
    public static async Task<string> RunAsync(CancellationToken ct)
    {
        if (Environment.ProcessPath != Installer.InstalledProgram && !(OperatingSystem.IsWindows() && Installer.InstalledProgram.Equals(Environment.ProcessPath, StringComparison.OrdinalIgnoreCase)))
            throw new AgentException("Only an installed agent can update itself. Use \"install\" with the new version.");
        var config = AgentConfig.Load() ?? throw new AgentException("This agent is not enrolled.");
        var failed = FailedUpdate.Load();
        using var nexus = new NexusClient(config.Server, config.Pin);
        if ((await nexus.AskForUpdateAsync(new(HostReader.Version, HostReader.System, failed?.Problem), config.Credential, ct)).Version is not { } version)
        {
            FailedUpdate.Forget();
            return "Nothing to update.";
        }
        if (failed is { RolledBack: true } && failed.Version == version && DateTimeOffset.UtcNow - failed.At < RestAfterRollback)
            return $"Version {version} did not start here. It is tried again a day after that.";

        var rolledBack = false;
        try
        {
            using var github = new HttpClient(new SocketsHttpHandler { UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = TimeSpan.FromMinutes(1) };
            var program = Installer.InstalledProgram + ".new";
            await FetchAsync([
                ("GitHub", (file, stop) => github.GetStreamAsync(AgentRelease.Address(version, file), stop)),
                ("Nexus", (file, stop) => nexus.OpenReleaseFileAsync(file, config.Credential, stop)),
            ], version, HostReader.Version, HostReader.System, PublicKey, program, ct);
            if (!await Installer.ReplaceAsync(program))
            {
                rolledBack = true;
                throw new AgentException($"Version {version} did not keep running, so {HostReader.Version} was put back.");
            }
        }
        catch (Exception e) when (e is AgentException or IOException or UnauthorizedAccessException)
        {
            new FailedUpdate(version, e.Message, rolledBack, DateTimeOffset.UtcNow).Save();
            throw e as AgentException ?? new AgentException(e.Message, e);
        }
        FailedUpdate.Forget();
        return $"Updated from {HostReader.Version} to {version}.";
    }

    /// <summary>
    /// Puts the program in a file, from the first place that has a good one. Each place is tried from the start: something on the way
    /// to GitHub may answer in its name.
    /// </summary>
    public static async Task FetchAsync(IReadOnlyList<(string Name, Func<string, CancellationToken, Task<Stream>> OpenAsync)> places, string version, string current, string system, string publicKey, string path, CancellationToken ct)
    {
        if (!AgentRelease.IsNewer(version, current))
            throw new AgentException($"Nexus asks for version \"{version}\", which is not newer than {current}.");
        if (AgentRelease.ProgramFor(system) is not { } file)
            throw new AgentException($"There is no program for {system}.");
        if (publicKey == "")
            throw new AgentException("This agent was not made by a release, so it can't check one.");
        List<string> problems = [];
        foreach (var (name, open) in places)
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(MaxDuration);
            try
            {
                var sums = await ReadAsync(AgentRelease.Sums);
                var expected = Check(sums, await ReadAsync(AgentRelease.Signature), publicKey, version, file);
                await SaveAsync(expected);
                return;
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is (AgentException or HttpRequestException or IOException or OperationCanceledException))
            {
                File.Delete(path);
                problems.Add($"{name}: {(e is OperationCanceledException ? "it took too long." : e.Message)}");
            }

            async Task<byte[]> ReadAsync(string small)
            {
                await using var stream = await open(small, limit.Token);
                var buffer = new byte[16 * 1024];
                var length = await stream.ReadAtLeastAsync(buffer, buffer.Length, throwOnEndOfStream: false, limit.Token);
                return length < buffer.Length ? buffer[..length] : throw new AgentException($"{small} is too large.");
            }

            async Task SaveAsync(string expected)
            {
                File.Delete(path);
                await using var stream = await open(file, limit.Token);
                var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
                if (!OperatingSystem.IsWindows())
                    options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; // it can't be started before it was checked
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                await using (var target = new FileStream(path, options))
                {
                    var (buffer, total) = (new byte[81920], 0L);
                    while (await stream.ReadAsync(buffer, limit.Token) is var read and > 0)
                    {
                        if ((total += read) > AgentRelease.MaxProgramBytes)
                            throw new AgentException("The program is too large.");
                        hash.AppendData(buffer, 0, read);
                        await target.WriteAsync(buffer.AsMemory(0, read), limit.Token);
                    }
                }
                if (Convert.ToHexStringLower(hash.GetHashAndReset()) != expected)
                    throw new AgentException("The program is not the one that was signed.");
                if (!OperatingSystem.IsWindows())
                    File.SetUnixFileMode(path, (UnixFileMode)0b111_101_101);
            }
        }
        throw new AgentException($"Version {version} could not be fetched. {string.Join(" ", problems)}");
    }

    /// <summary>The SHA-256 that the program must have. The version is signed too, or an old release could be passed off as a new one.</summary>
    private static string Check(byte[] sums, byte[] signature, string publicKey, string version, string file)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            if (!key.VerifyData(sums, signature, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence))
                throw new AgentException("The signature is not right.");
        }
        catch (Exception e) when (e is CryptographicException or FormatException)
        {
            throw new AgentException("The signature can't be checked.", e);
        }
        var lines = Encoding.UTF8.GetString(sums).Split('\n');
        if (lines[0] != $"sockless-nexus-agent {version}")
            throw new AgentException("The signature is for another version.");
        return lines.Skip(1).Select(l => l.Split("  ")).FirstOrDefault(l => l is [{ Length: 64 }, var name] && name == file)?[0] ?? throw new AgentException($"{file} is not in this release.");
    }
}

/// <summary>Kept for the next time that Nexus is asked, so that people see it there.</summary>
/// <param name="RolledBack">The new version was installed and did not run. Trying that every hour would only restart the agent.</param>
internal sealed record FailedUpdate(string Version, string Problem, bool RolledBack, DateTimeOffset At)
{
    private static string FilePath => Path.Combine(AgentConfig.Folder, "failed-update.json");

    public static FailedUpdate? Load()
    {
        try
        {
            return JsonSerializer.Deserialize(File.ReadAllText(FilePath), AgentJson.Default.FailedUpdate);
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    public void Save() => File.WriteAllText(FilePath, JsonSerializer.Serialize(this, AgentJson.Default.FailedUpdate));

    public static void Forget() => File.Delete(FilePath);
}
