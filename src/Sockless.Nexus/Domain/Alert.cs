namespace Sockless.Nexus.Domain;

/// <summary>What messages can be turned on and off by. Stored by name.</summary>
public enum AlertKind { NewDevice, NewPrivateDevice, MissingDevice, Source, Agent, AddressConflict, Identity, Change, Warranty, Software, Vulnerability, Backup, EndOfSupport, Storage, HomeAssistant, HomeAssistantUpdate, ZigbeeOffline, ZigbeeBattery, Ups, BackupServer, OldBackup, DeviceUpdate }

/// <summary>A problem that is going on. Kept in the database, so a restart neither forgets nor repeats it.</summary>
public sealed class Alert
{
    public Guid Id { get; init; } = Guid.CreateVersion7();

    /// <summary>Says what it is about, such as "missing:{device}". There is one alert for each.</summary>
    public required string Key { get; set; }
    public AlertKind Kind { get; init; }

    /// <summary>The device, source or change that it is about.</summary>
    public Guid SubjectId { get; set; }
    public required string Title { get; set; }
    public string Message { get; set; } = "";

    /// <summary>Rises when it gets worse, and is then announced again.</summary>
    public int Stage { get; set; }
    public DateTimeOffset FirstSeen { get; init; }
    public DateTimeOffset LastSeen { get; set; }

    /// <summary>When it had lasted long enough to be a problem. Null before that.</summary>
    public DateTimeOffset? OpenedAt { get; set; }
    public DateTimeOffset? AnnouncedAt { get; set; }

    /// <summary>The page about it, for who may open it.</summary>
    public string? Link(System.Security.Claims.ClaimsPrincipal user) => Kind switch
    {
        AlertKind.Source or AlertKind.Identity => user.Can(Capabilities.RunCollections) ? $"/sources/{SubjectId}" : null,
        AlertKind.Backup => user.Can(Capabilities.ManageSources) ? $"/sources/{SubjectId}/backups" : null,
        AlertKind.Agent => user.Can(Capabilities.RunCollections) ? $"/agents/{SubjectId}" : null,
        AlertKind.Change => $"/changes/{SubjectId}",
        AlertKind.Software => user.Can(Capabilities.RunCollections) ? $"/software/jobs/{SubjectId}" : null,
        AlertKind.Vulnerability => user.Can(Capabilities.RunCollections) ? $"/software/vulnerabilities?machine={SubjectId}" : null,
        AlertKind.EndOfSupport when Key == KeyFor(Kind, $"device/{SubjectId}") || Key == KeyFor(Kind, $"entered/{SubjectId}") => $"/devices/{SubjectId}",
        AlertKind.EndOfSupport => user.Can(Capabilities.RunCollections) ? $"/software/machines/{SubjectId}" : null,
        AlertKind.BackupServer => Key.Contains("/job/") ? "/backups?view=jobs" : Key.Contains("/store/") ? "/backups?view=stores" : "/backups",
        AlertKind.OldBackup => "/backups",
        _ => $"/devices/{SubjectId}",
    };

    public static string KeyFor(AlertKind kind, object subject) => $"{kind}:{subject}";
}

/// <summary>What the receiver of the webhook understands.</summary>
public enum WebhookFormat { Off, Slack, Discord, Ntfy, Json }

public enum MailSecurity
{
    /// <summary>Starts unencrypted and then has to switch, usually port 587.</summary>
    StartTls,

    /// <summary>Encrypted from the start, usually port 465.</summary>
    Tls,

    /// <summary>For a mail server on your own network that needs no login.</summary>
    None,
}

/// <summary>Where messages go. There is at most one row.</summary>
public sealed class AlertSettings
{
    public const int OnlyId = 1;

    public int Id { get; init; } = OnlyId;
    public WebhookFormat WebhookFormat { get; set; }

    /// <summary>Encrypted, because whoever has the address can send messages.</summary>
    public string ProtectedWebhookUrl { get; set; } = "";
    public string WebhookHost { get; set; } = "";

    /// <summary>Empty means no email.</summary>
    public string MailServer { get; set; } = "";
    public int MailPort { get; set; } = 587;
    public MailSecurity MailSecurity { get; set; }
    public string MailUser { get; set; } = "";

    /// <summary>Encrypted.</summary>
    public string ProtectedMailPassword { get; set; } = "";
    public string MailFrom { get; set; } = "";
    public string MailTo { get; set; } = "";

    /// <summary>Shown in Nexus, but not sent. Phones that make up an address are too many to begin with.</summary>
    public List<AlertKind> Muted { get; set; } = [AlertKind.NewPrivateDevice];

    /// <summary>How long before the end of a warranty it is worth a message.</summary>
    public int WarrantyDays { get; set; } = DefaultWarrantyDays;
    public const int DefaultWarrantyDays = 30;

    /// <summary>How old the newest backup of a machine may get. By default a bit more than a week, for who makes one every week.</summary>
    public int BackupDays { get; set; } = DefaultBackupDays;
    public const int DefaultBackupDays = 8;

    public bool HasReceiver => WebhookFormat != WebhookFormat.Off || MailServer != "";

    public object Snapshot() => new
    {
        WebhookFormat = WebhookFormat.ToString(), WebhookHost, MailServer, MailPort, MailSecurity = MailSecurity.ToString(), MailUser, MailFrom, MailTo,
        Muted = Muted.Select(k => k.ToString()).ToArray(), WarrantyDays, BackupDays,
    };
}
