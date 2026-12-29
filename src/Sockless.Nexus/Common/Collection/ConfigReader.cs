using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.Collection;

/// <summary>Reads the whole configuration of one kind of system, for a backup. Like a collector, it can't change anything there.</summary>
public interface IConfigReader
{
    SourceKind Kind { get; }
    ConfigFormat Format { get; }

    /// <summary>For the name of a downloaded file.</summary>
    string Extension { get; }

    /// <summary>What an Admin has to know or set up first, one point a line.</summary>
    string[] Steps { get; }

    /// <summary>How to put a copy back. Nexus doesn't do that.</summary>
    string Restore { get; }

    /// <exception cref="SourceException">It can't be read, or not completely. The message never holds a part of it.</exception>
    Task<string> ReadAsync(SourceConnection connection, CancellationToken ct);
}
