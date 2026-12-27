using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;

namespace Sockless.Nexus.Common;

/// <summary>Encrypts tokens, passwords and keys for other systems before they go into the database.</summary>
public sealed class SecretVault(IDataProtectionProvider protection)
{
    private readonly IDataProtector _protector = protection.CreateProtector("source-secret");

    public string Protect(Dictionary<string, string> fields) => _protector.Protect(JsonSerializer.Serialize(fields));
    public string ProtectText(string secret) => _protector.Protect(secret);
    public string RevealText(string secret) => _protector.Unprotect(secret);
    public Dictionary<string, string> Reveal(string fields) => fields == "" ? [] : JsonSerializer.Deserialize<Dictionary<string, string>>(_protector.Unprotect(fields)) ?? [];
}
