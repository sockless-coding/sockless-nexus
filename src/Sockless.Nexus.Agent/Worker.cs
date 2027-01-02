using System.Text.Json;
using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

/// <summary>
/// Changes software when Nexus asks for it. It runs apart from the agent, as root, and only for as long as there is something to do.
/// Nexus only gives it orders when an Admin turned that on for this machine.
/// </summary>
internal static class Worker
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(20);

    /// <returns>What it did, for the log. Null when there was nothing to do.</returns>
    public static async Task<string?> RunAsync(CancellationToken ct)
    {
        var config = AgentConfig.Load() ?? throw new AgentException("This agent is not enrolled.");
        Progress? progress = null;
        if (SoftwareReader.ManagerFor(line => progress?.Say(line)) is not { } manager)
            return null;
        using var only = Lock();
        if (only is null)
            return null;
        if (manager is WindowsSoftware windows)
            windows.RefreshWhenOld();

        using var nexus = new NexusClient(config.Server, config.Pin);
        List<string> log = [];
        // One that was started and never finished: the machine went off, or this was stopped.
        var result = AfterBreak(Memory.Load());
        var (started, changed) = (DateTimeOffset.UtcNow, result is not null);
        while (true)
        {
            var request = new WorkRequest(HostReader.Version, DateTimeOffset.Now, result) { KnowsPower = true, KnowsCheck = true };
            if (changed)
                request = WithSoftware(request, manager);
            var answer = await nexus.AskForWorkAsync(request, config.Credential, ct);
            Memory.Forget();
            if (result?.Restarting == true)
            {
                manager.Restart();
                return "Restarting.";
            }
            if (result?.ShuttingDown == true)
            {
                manager.ShutDown();
                return "Shutting down.";
            }
            (result, changed) = (null, false);
            if (answer.Order is { } order)
            {
                progress = new(lines => nexus.TellProgressAsync(new(order.Id, lines), config.Credential));
                result = Do(manager, order, Memory.Save);
                changed = order.Action == WorkAction.Check || result.Outcome is WorkOutcome.Applied or WorkOutcome.Partial;
                Memory.Save(result);
                await progress.DisposeAsync(); // before the result: after that, Nexus takes no more
                progress = null;
                log.Add($"{order.Action}, {order.Step}: {result.Outcome}. {result.Message}".TrimEnd());
            }
            else if (answer.WaitSeconds is { } wait && DateTimeOffset.UtcNow - started < Longest)
                await Task.Delay(TimeSpan.FromSeconds(Math.Clamp(wait, 1, 60)), ct);
            else
                return log.Count == 0 ? null : string.Join(" ", log);
        }
    }

    /// <summary>
    /// One that couldn't tell Nexus that it shuts down stayed on. By now somebody may count on it, or have turned it on again, so it
    /// doesn't make up for that.
    /// </summary>
    internal static WorkResult? AfterBreak(WorkResult? remembered) =>
        remembered is { ShuttingDown: true } ? new(remembered.Id, WorkOutcome.Refused) { Message = "It couldn't reach Nexus at that moment, so it didn't shut down." } : remembered;

    /// <param name="remember">Called before anything changes, with what is true if this never comes back.</param>
    public static WorkResult Do(ISoftwareManager manager, WorkOrder order, Action<WorkResult> remember)
    {
        List<PlannedChange> changes;
        try
        {
            if (order.Step == WorkStep.Apply && order.Until < DateTimeOffset.UtcNow)
                throw new AgentException("The time in which it may be done is over.");
            if (order.Action == WorkAction.Restart)
            {
                changes = [new("restart", "This machine", SoftwareForm.SystemUpdate, "running", "restarted")];
                return new(order.Id, order.Step == WorkStep.Plan ? WorkOutcome.Planned : WorkOutcome.Applied) { Changes = changes, Restarting = order.Step == WorkStep.Apply };
            }
            if (order.Action == WorkAction.ShutDown)
            {
                changes = [new("shutdown", "This machine", SoftwareForm.SystemUpdate, "running", "off")];
                return new(order.Id, order.Step == WorkStep.Plan ? WorkOutcome.Planned : WorkOutcome.Applied) { Changes = changes, ShuttingDown = order.Step == WorkStep.Apply };
            }
            if (order.Action == WorkAction.Wake)
            {
                if (order is not { Step: WorkStep.Apply, Wake: { } target })
                    throw new AgentException("It is not said what to wake.");
                Waker.Wake(target, HostReader.OwnNetworks());
                return new(order.Id, WorkOutcome.Applied);
            }
            if (order.Action == WorkAction.Check)
            {
                manager.Refresh();
                return new(order.Id, WorkOutcome.Planned);
            }
            // Not again between a preview and its confirmation, or it would differ for no reason.
            if (order.Step == WorkStep.Plan || order.Expected is null)
                manager.Refresh();
            changes = manager.Plan(order);
            if (order.Step == WorkStep.Plan)
                return new(order.Id, WorkOutcome.Planned) { Changes = changes, Message = manager.LeftOut(order) };
            if (order.Expected is { } expected ? !Same(expected, changes) : changes.Exists(c => c.To is null))
                throw new AgentException(order.Expected is null ? $"It would remove {string.Join(", ", changes.Where(c => c.To is null).Select(c => c.Name).Take(5))}. A person has to look at that."
                    : "It would no longer do what the preview showed. Make a new preview.");
        }
        catch (Exception e) when (e is AgentException or IOException or UnauthorizedAccessException or JsonException)
        {
            return new(order.Id, WorkOutcome.Refused) { Message = e.Message };
        }

        string? problem = null;
        if (changes.Count > 0)
        {
            remember(new(order.Id, WorkOutcome.Unknown) { Message = "The machine stopped halfway.", Changes = changes });
            try
            {
                problem = manager.Apply(order, changes);
            }
            catch (Exception e) when (e is AgentException or IOException or JsonException)
            {
                problem = e.Message;
            }
        }
        var done = changes.Where(manager.IsDone).ToList();
        if (done.Count < changes.Count)
            problem ??= "The package manager reported no problem, but not everything is there.";
        return new(order.Id, problem is null ? WorkOutcome.Applied : WorkOutcome.Partial)
        {
            Message = problem is null ? manager.LeftOut(order) : $"{done.Count} of {changes.Count} were done. {problem}", Changes = [.. (problem is null ? changes : done).Select(manager.Outcome)],
            Restarting = problem is null && order.MayRestart && (order.Until is null || order.Until > DateTimeOffset.UtcNow) && manager.RestartNeeded(),
        };
    }

    private static bool Same(List<PlannedChange> a, List<PlannedChange> b) =>
        a.Select(c => (c.Form, c.Id, c.From, c.To)).ToHashSet().SetEquals(b.Select(c => (c.Form, c.Id, c.From, c.To)));

    private static WorkRequest WithSoftware(WorkRequest request, ISoftwareManager manager)
    {
        try
        {
            var software = manager.Read([]);
            return request with { Software = software, SoftwareHash = SoftwareReader.Hash(software) };
        }
        catch (Exception e) when (e is AgentException or IOException or UnauthorizedAccessException or JsonException)
        {
            return request; // the next report has it
        }
    }

    /// <summary>Null when another one is at work.</summary>
    private static FileStream? Lock()
    {
        try
        {
            return new(Path.Combine(AgentConfig.Folder, "work.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>What Nexus hasn't heard yet. It survives a restart.</summary>
    private static class Memory
    {
        private static string FilePath => Path.Combine(AgentConfig.Folder, "work.json");

        public static WorkResult? Load()
        {
            try
            {
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), ProtocolJson.Default.WorkResult);
            }
            catch (Exception e) when (e is IOException or JsonException)
            {
                return null;
            }
        }

        public static void Save(WorkResult result)
        {
            using (var file = new FileStream(FilePath + ".new", FileMode.Create))
            {
                JsonSerializer.Serialize(file, result, ProtocolJson.Default.WorkResult);
                file.Flush(flushToDisk: true);
            }
            File.Move(FilePath + ".new", FilePath, overwrite: true);
        }

        public static void Forget() => File.Delete(FilePath);
    }
}
