using Sockless.Nexus.Protocol;

namespace Sockless.Nexus.Agent;

internal static class AgentLoop
{
    /// <summary>Reports until it is stopped. Whatever goes wrong, it tries again later.</summary>
    public static async Task RunAsync(AgentConfig config, CancellationToken ct)
    {
        using var client = new NexusClient(config.Server, config.Pin);
        var (settings, failures) = (new ReportResponse(15, []), -1); // -1: nothing was said yet
        var early = false;
        while (!ct.IsCancellationRequested)
        {
            var wait = TimeSpan.FromMinutes(settings.IntervalMinutes);
            List<UpsReport> ups = [];
            try
            {
                // Looking for updates takes a while, and has nothing to do with the power.
                var report = VeeamReader.Add(await UpsReader.OfThisMachine.AddAsync(early ? HostReader.Read() : SoftwareReader.Add(HostReader.Read(), settings.SoftwareHash), ct));
                await Scanner.ScanAsync(settings.ScanNetworks, report, ct);
                var before = settings;
                var answer = await client.ReportAsync(report, config.Credential, ct);
                settings = answer with { IntervalMinutes = Math.Clamp(answer.IntervalMinutes, 1, 1440) };
                if (failures != 0)
                    Console.WriteLine($"Reported to {config.Server}. Next time in {settings.IntervalMinutes} minutes.");
                failures = 0;
                ups = report.Ups;
                // Networks were chosen since the last time: look at them soon, and not only at the next round.
                wait = settings.ScanNetworks.Except(before.ScanNetworks).Any() ? TimeSpan.FromMinutes(1) : TimeSpan.FromMinutes(settings.IntervalMinutes);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                failures = Math.Max(failures, 0) + 1;
                if (failures % 10 == 1)
                    Console.Error.WriteLine(e is AgentException ? e.Message : e.ToString());
                wait = TimeSpan.FromMinutes(Math.Min(Math.Pow(2, Math.Min(failures, 5)) / 2, settings.IntervalMinutes));
            }
            // Not all at the same moment after a power cut.
            early = await UpsReader.OfThisMachine.WaitAsync(wait * (0.9 + Random.Shared.NextDouble() * 0.2), ups, ct);
        }
    }
}
