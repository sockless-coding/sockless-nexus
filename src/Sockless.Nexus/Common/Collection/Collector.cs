using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.Collection;

/// <summary>Reads one kind of system. It can't change anything there: that is a separate interface.</summary>
public interface ICollector
{
    SourceKind Kind { get; }
    string Label { get; }
    string AddressHint { get; }

    /// <summary>What to set up on the other side first, one step a line.</summary>
    string[] Steps { get; }
    SourceField[] Fields { get; }

    /// <summary>Nexus makes a key pair for it, and shows the public half.</summary>
    bool UsesSshKey => false;

    /// <summary>The address in the form it is stored in, or null when it makes no sense.</summary>
    string? ParseAddress(string text);

    /// <exception cref="SourceException">Nothing useful could be read. The message is for people.</exception>
    Task<Snapshot> CollectAsync(SourceConnection connection, CancellationToken ct);
}

/// <param name="ForChanges">Rights that only a changer gets, never a collector. May be left out.</param>
/// <param name="IsOptional">All of these are given together, or none.</param>
/// <param name="IsFlag">A checkbox. Stored as "true", or not at all.</param>
public sealed record SourceField(string Name, string Label, string? Hint = null, bool Secret = false, bool IsFlag = false, bool ForChanges = false, bool IsOptional = false);

public sealed record SourceConnection(string Address, IReadOnlyDictionary<string, string> Fields, string? Pin)
{
    public string this[string field] => Fields.GetValueOrDefault(field, "");
}

/// <summary>The message is shown to people, so it never holds a secret.</summary>
public class SourceException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>The other side has an unknown certificate or host key. An Admin can accept the fingerprint.</summary>
public sealed class UntrustedSourceException(string fingerprint, bool changed) : SourceException(changed
    ? "Its certificate or host key is not the one that was accepted. Nothing was sent to it."
    : "Its certificate or host key is not known yet. Compare the fingerprint on the device, and accept it if it is the same.")
{
    public string Fingerprint => fingerprint;
}
