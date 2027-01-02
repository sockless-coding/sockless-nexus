namespace Sockless.Nexus.Domain;

/// <summary>Stored by name.</summary>
public enum ReportKind
{
    Status,

    /// <summary>What can go wrong, and how bad that would be.</summary>
    Risks,

    /// <summary>How everything is put together. To have on paper when Nexus itself is down.</summary>
    Lab,

    /// <summary>Everything that happened in a short time, in order.</summary>
    Incident,
}

/// <summary>A report as it was made. It keeps its own figures and names, so an old one still shows what was true that day.</summary>
public sealed class Report
{
    public Guid Id { get; init; } = Guid.CreateVersion7();
    public ReportKind Kind { get; init; }

    /// <summary>The same as <see cref="To"/> when it isn't about a period.</summary>
    public DateTimeOffset From { get; init; }

    /// <summary>Not part of the period any more.</summary>
    public DateTimeOffset To { get; init; }
    public DateTimeOffset MadeAt { get; init; }

    /// <summary>Who asked for it. Null when it was made on schedule.</summary>
    public string? By { get; init; }
    public List<ReportSection> Sections { get; init; } = [];

    /// <summary>Until when it is worth trying to send a message about it. Null when nobody has to hear of it, or has.</summary>
    public DateTimeOffset? SendUntil { get; set; }

    /// <summary>What a language model made of it. Never a source of figures, and the report is complete without.</summary>
    public string? Summary { get; set; }

    /// <summary>The name of the model that wrote it.</summary>
    public string? SummaryBy { get; set; }
    public DateTimeOffset? SummaryAt { get; set; }

    /// <summary>Since when one is being written. Null when none is.</summary>
    public DateTimeOffset? SummaryAskedAt { get; set; }

    /// <summary>Why the last try gave none.</summary>
    public string? SummaryProblem { get; set; }

    public string Title => Kind switch
    {
        ReportKind.Risks => $"Risks on {Day(MadeAt)}",
        ReportKind.Lab => $"The lab on {Day(MadeAt)}",
        ReportKind.Incident => $"What happened from {Minute(From)} to {Minute(To)}",
        _ => $"Status from {Day(From)} to {Day(To.AddTicks(-1))}",
    };

    /// <summary>A description of the lab has nothing that stands out.</summary>
    public bool CanSummarise => Kind != ReportKind.Lab;

    /// <summary>How much more there is of something than in an earlier report. Null when one of them can't tell, or it was about a period.</summary>
    public int? MoreThan(Report earlier, ReportSection section) =>
        section.IsNow && earlier.Sections.Find(s => s.Id == section.Id) is { IsNow: true, Count: { } before } ? section.Count - before : null;

    private static string Minute(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd HH:mm");
    private static string Day(DateTimeOffset at) => at.UtcDateTime.ToString("yyyy-MM-dd");
}

/// <param name="Id">For links within the page, such as "missing".</param>
/// <param name="IsNow">How it was when the report was made, and not what happened in the period.</param>
/// <param name="Count">How many there were. What nobody could tell is in the rows, but doesn't count. Null when nobody can tell at all, which is not none.</param>
/// <param name="Left">How many rows were left out, because there were too many.</param>
/// <param name="Empty">What to say when there are no rows. Not knowing something is never the same as having nothing to say.</param>
public sealed record ReportSection(string Id, string Title, bool IsNow, int? Count, int Left, string Empty, List<ReportRow> Rows)
{
    /// <summary>What to keep in mind when reading it, such as what Nexus can't know.</summary>
    public string? Note { get; init; }
}

/// <param name="Link">A page in Nexus. Used when it isn't about a device, or that page says more.</param>
public sealed record ReportRow(string Subject, string Text, DateTimeOffset? At)
{
    public Guid? DeviceId { get; init; }
    public string? Link { get; init; }
}

public enum ReportCadence { Off, Weekly, Monthly }

/// <summary>When reports are made by themselves. There is at most one row.</summary>
public sealed class ReportSchedule
{
    public const int OnlyId = 1;

    public int Id { get; init; } = OnlyId;
    public ReportCadence Cadence { get; set; }

    /// <summary>In UTC, like every time that Nexus shows.</summary>
    public TimeOnly At { get; set; } = new(6, 0);

    /// <summary>Tell the receivers of alerts about it.</summary>
    public bool Send { get; set; }

    /// <summary>Ask the language model for a summary, when it can be asked at that moment.</summary>
    public bool Summarise { get; set; }

    /// <summary>Where people open Nexus, for the link in the message. Nexus can't know it by itself.</summary>
    public string Address { get; set; } = "";

    /// <summary>The last moment that was dealt with.</summary>
    public DateTimeOffset LastDue { get; set; }

    /// <summary>The last moment at which a report was due: a Monday, or the first of a month. Null when it is off.</summary>
    public DateTimeOffset? DueAt(DateTimeOffset now)
    {
        var today = DateOnly.FromDateTime(now.UtcDateTime);
        DateTimeOffset Moment(DateOnly day) => new(day.ToDateTime(At), TimeSpan.Zero);
        switch (Cadence)
        {
            case ReportCadence.Weekly:
                var monday = today.AddDays(-(((int)today.DayOfWeek + 6) % 7));
                return Moment(monday) <= now ? Moment(monday) : Moment(monday.AddDays(-7));
            case ReportCadence.Monthly:
                var first = new DateOnly(today.Year, today.Month, 1);
                return Moment(first) <= now ? Moment(first) : Moment(first.AddMonths(-1));
            default:
                return null;
        }
    }

    /// <summary>Whole days in UTC: the week or month before the day that it was due.</summary>
    public (DateTimeOffset From, DateTimeOffset To) PeriodBefore(DateTimeOffset due)
    {
        var to = new DateTimeOffset(due.UtcDateTime.Date, TimeSpan.Zero);
        return (Cadence == ReportCadence.Monthly ? to.AddMonths(-1) : to.AddDays(-7), to);
    }

    public object Snapshot() => new { Cadence = Cadence.ToString(), At = At.ToString("HH:mm"), Send, Summarise, Address };
}
