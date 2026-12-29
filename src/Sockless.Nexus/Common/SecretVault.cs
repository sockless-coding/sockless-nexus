using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Sockless.Nexus.Common;

/// <summary>Encrypts tokens, passwords and keys for other systems before they go into the database.</summary>
public sealed class SecretVault(IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("source-secret"), _files = protection.CreateProtector("config-backup");

    public string Protect(Dictionary<string, string> fields) => _protector.Protect(JsonSerializer.Serialize(fields));
    public string ProtectText(string secret) => _protector.Protect(secret);
    public string RevealText(string secret) => _protector.Unprotect(secret);

    /// <summary>For something larger, which is compressed first.</summary>
    public byte[] ProtectFile(string text)
    {
        using var packed = new MemoryStream();
        using (var gzip = new GZipStream(packed, CompressionLevel.Optimal))
            gzip.Write(Encoding.UTF8.GetBytes(text));
        return _files.Protect(packed.ToArray());
    }

    public string RevealFile(byte[] secret)
    {
        using var reader = new StreamReader(new GZipStream(new MemoryStream(_files.Unprotect(secret)), CompressionMode.Decompress), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public Dictionary<string, string> Reveal(string fields) => fields == "" ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(_protector.Unprotect(fields)) ?? [];
}
