using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Messages.Transport;
using ConnectionInfo = Renci.SshNet.ConnectionInfo;

namespace Sockless.Nexus.Common.Collection;

/// <summary>SSH to a device with a key of its own. The host key has to be the pinned one, and there is no way around that.</summary>
public sealed class PinnedSsh : IDisposable
{
    private const int MaxOutput = 16 * 1024 * 1024;
    private readonly SshClient _client;

    private PinnedSsh(SshClient client) => _client = client;

    /// <summary>Only for tests: holds the input back, so that the command can end first.</summary>
    public TimeSpan InputDelay { get; set; }

    public static async Task<PinnedSsh> ConnectAsync(SourceConnection connection, bool allowOldAlgorithms, CancellationToken ct)
    {
        var client = await ConnectAsync(connection, allowOldAlgorithms, info => new SshClient(info), ct);
        return new(client);
    }

    /// <summary>Also for the other clients of the library, such as the one for NETCONF.</summary>
    public static async Task<T> ConnectAsync<T>(SourceConnection connection, bool allowOldAlgorithms, Func<ConnectionInfo, T> create, CancellationToken ct) where T : BaseClient
    {
        var address = new Uri(connection.Address);
        using var key = new MemoryStream(Encoding.ASCII.GetBytes(connection[SshKey.Field]));
        var info = new ConnectionInfo(address.Host.Trim('[', ']'), address.Port, connection["user"], new PrivateKeyAuthenticationMethod(connection["user"], new PrivateKeyFile(key))) { Timeout = TimeSpan.FromSeconds(20) };
        if (!allowOldAlgorithms)
            RemoveOld(info);

        var client = create(info);
        string? refused = null;
        client.HostKeyReceived += (_, e) =>
        {
            var fingerprint = "SHA256:" + e.FingerPrintSHA256;
            e.CanTrust = fingerprint == connection.Pin;
            refused = e.CanTrust ? null : fingerprint;
        };
        try
        {
            await client.ConnectAsync(ct);
            return client;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            client.Dispose();
            throw refused is not null ? new UntrustedSourceException(refused, changed: connection.Pin is not null) : e switch
            {
                SshAuthenticationException => new SourceException("It refused the sign-in. Is the public key of Nexus stored with this user?", e),
                SshConnectionException { DisconnectReason: DisconnectReason.KeyExchangeFailed } => new SourceException("It only knows encryption that is too old. That can be allowed in the settings of this source, if the kind supports it.", e),
                _ => new SourceException($"It can't be reached: {e.Message}", e),
            };
        }
    }

    /// <summary>What current systems switched off themselves.</summary>
    private static void RemoveOld(ConnectionInfo info)
    {
        Remove(info.KeyExchangeAlgorithms);
        Remove(info.Encryptions);
        Remove(info.HmacAlgorithms);
        Remove(info.HostKeyAlgorithms);

        static void Remove<T>(IDictionary<string, T> algorithms)
        {
            foreach (var name in algorithms.Keys.Where(n => n is "ssh-rsa" or "ssh-dss" || n.Contains("sha1") || n.Contains("md5") || n.Contains("cbc") || n.Contains("3des") || n.Contains("arcfour")).ToList())
                algorithms.Remove(name);
        }
    }

    /// <summary>Runs a fixed command and gives it data on standard input. Values belong in the data, never in the command. The exit code alone doesn't prove that the command read the data.</summary>
    public async Task<(string Output, string Error, int Exit)> RunAsync(string fixedCommand, string input, CancellationToken ct)
    {
        using var command = _client.CreateCommand(fixedCommand);
        try
        {
            var running = command.ExecuteAsync(ct);
            if (InputDelay > TimeSpan.Zero)
                await Task.Delay(InputDelay, ct);
            try
            {
                await using var stream = command.CreateInputStream();
                await stream.WriteAsync(Encoding.UTF8.GetBytes(input), ct);
            }
            catch (Exception e) when (e is InvalidOperationException or SshException or IOException)
            {
                // A command that is refused can end before it read anything. What it said and its exit code explain that better. When the connection was lost, this throws.
                await running.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            await running;
        }
        catch (Exception e) when (e is SshException or IOException or ObjectDisposedException or TimeoutException)
        {
            throw new SourceException("The connection was lost while a script was running.", e);
        }
        if (command.OutputStream.Length > MaxOutput)
            throw new SourceException("The answer is too large.");
        return (command.Result, command.Error, command.ExitStatus ?? -1);
    }

    public void Dispose() => _client.Dispose();

    /// <summary>host or host:port, stored as ssh://host:port/.</summary>
    public static string? ParseAddress(string text, int defaultPort = 22)
    {
        text = text.Trim();
        if (!text.Contains("://"))
            text = "ssh://" + text;
        return Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri is { Scheme: "ssh", UserInfo: "" } && uri.Host != "" ? $"ssh://{uri.Host}:{(uri.Port > 0 ? uri.Port : defaultPort)}/" : null;
    }
}

/// <summary>Nexus makes a key pair for each source. The private half never leaves the server, and is never shown.</summary>
public static class SshKey
{
    public const string Field = "privateKey";

    /// <summary>RSA, because old switches know nothing newer.</summary>
    public static string Create()
    {
        using var rsa = RSA.Create(3072);
        return rsa.ExportPkcs8PrivateKeyPem();
    }

    /// <summary>The line for authorized_keys.</summary>
    public static string PublicLine(string privatePem)
    {
        using var rsa = RSA.Create();
        rsa.ImportFromPem(privatePem);
        var key = rsa.ExportParameters(includePrivateParameters: false);
        using var blob = new MemoryStream();
        Span<byte> length = stackalloc byte[4];
        foreach (var part in (byte[][])["ssh-rsa"u8.ToArray(), Positive(key.Exponent!), Positive(key.Modulus!)])
        {
            BinaryPrimitives.WriteInt32BigEndian(length, part.Length);
            blob.Write(length);
            blob.Write(part);
        }
        return $"ssh-rsa {Convert.ToBase64String(blob.ToArray())} sockless-nexus";

        static byte[] Positive(byte[] number) => number[0] >= 0x80 ? [0, .. number] : number;
    }
}
