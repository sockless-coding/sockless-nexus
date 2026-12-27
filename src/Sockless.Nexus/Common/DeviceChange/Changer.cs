using Sockless.Nexus.Common.Collection;
using Sockless.Nexus.Domain;

namespace Sockless.Nexus.Common.DeviceChange;

/// <summary>
/// Changes one kind of system. Only <see cref="DeviceChanger"/> may use it, after a person confirmed the preview. Collectors know
/// nothing of it.
/// </summary>
public interface IChanger
{
    SourceKind Kind { get; }

    /// <summary>Which rights the account of Nexus needs on top of reading, one step a line.</summary>
    string[] Steps { get; }

    /// <summary>What happens when Nexus loses contact halfway, for people.</summary>
    string Safety { get; }

    /// <summary>How long after losing contact the state no longer changes by itself.</summary>
    TimeSpan Settles { get; }

    bool Can(ChangeRequest request);

    /// <summary>Reads the live state and works out what would differ. Changes nothing.</summary>
    /// <exception cref="ChangeRefusedException">It can't be done, such as on an untested version.</exception>
    Task<ChangePlan> PlanAsync(SourceConnection connection, ChangeRequest request, CancellationToken ct);

    /// <summary>Makes the change, if the live state is still that of the plan.</summary>
    /// <exception cref="ChangeRefusedException">Nothing was changed, for certain. Any other exception means that nobody knows.</exception>
    Task<IAppliedChange> ApplyAsync(SourceConnection connection, ChangeRequest request, ChangePlan plan, CancellationToken ct);
}

public sealed record ChangePlan(List<ChangedValue> Values, ChangeRequest? Undo, List<string> Notes)
{
    public bool IsDone => Values.TrueForAll(v => v.Now == v.After);
    public bool IsSameAs(List<ChangedValue> values) => Values.SequenceEqual(values);
}

/// <summary>What was done and leaves nothing to check.</summary>
public sealed class DoneAction : IAppliedChange
{
    public Task KeepAsync(CancellationToken ct) => Task.CompletedTask;
    public Task UndoAsync(CancellationToken ct) => throw new SourceException("This can't be undone.");
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

/// <summary>A change that was made, and still has to prove itself.</summary>
public interface IAppliedChange : IAsyncDisposable
{
    /// <summary>What went wrong on the device although the change is stored.</summary>
    string? Problem => null;

    /// <summary>It was read back and is right. Before this, the device may take it back by itself.</summary>
    Task KeepAsync(CancellationToken ct);
    Task UndoAsync(CancellationToken ct);
}

/// <summary>Nothing was changed. The message is for people.</summary>
public sealed class ChangeRefusedException(string message, Exception? inner = null) : SourceException(message, inner);
