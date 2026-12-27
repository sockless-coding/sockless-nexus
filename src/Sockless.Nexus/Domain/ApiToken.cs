namespace Sockless.Nexus.Domain;

/// <summary>Lets another program, such as Sockless Gate, read the inventory. It can't change anything.</summary>
public sealed class ApiToken
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public string Name { get; init; } = "";

    /// <summary>Nexus can't show the token again, because it doesn't have it.</summary>
    public string Hash { get; init; } = "";
    public DateTimeOffset CreatedAt { get; init; } = DateTimeOffset.UtcNow;
    public DateTimeOffset? LastUsedAt { get; set; }
}
