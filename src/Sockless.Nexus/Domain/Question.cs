namespace Sockless.Nexus.Domain;

/// <summary>What a question is about, when it was asked from another page. Stored by name.</summary>
public enum QuestionAbout { Nothing, Alert, Configuration, Job, Advisory }

/// <summary>Something that a person asked the language model, and what came of it. Only that person can read it.</summary>
public sealed class Question
{
    /// <summary>For each person. The oldest go first.</summary>
    public const int Kept = 50;
    public const int MaxLength = 1000;

    public Guid Id { get; init; } = Guid.CreateVersion7();
    public Guid UserId { get; init; }
    public QuestionAbout About { get; init; }

    /// <summary>Which one of those. An id, or for an advisory its address.</summary>
    public string? AboutId { get; init; }

    /// <summary>In the words of the person, or the title of what it is about.</summary>
    public string Text { get; init; } = "";
    public DateTimeOffset AskedAt { get; init; } = DateTimeOffset.UtcNow;

    /// <summary>Null while nothing came of it yet.</summary>
    public DateTimeOffset? EndedAt { get; set; }
    public string? Answer { get; set; }

    /// <summary>Why there is no answer.</summary>
    public string? Problem { get; set; }

    /// <summary>The name of the model that answered.</summary>
    public string? By { get; set; }

    /// <summary>What Nexus looked up for it, in order.</summary>
    public List<QuestionStep> Steps { get; set; } = [];
}

/// <param name="Words">What was looked up, for people.</param>
/// <param name="Links">The pages that show the same. They come from Nexus, and never from the model.</param>
public sealed record QuestionStep(string Words, List<QuestionLink> Links);
public sealed record QuestionLink(string Title, string Url);
