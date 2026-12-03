namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>Configures shared worker scheduling, retries and retention.</summary>
/// <example><code>var options = new NotificationOutboxPolicy { MaxAttempts = 3 };</code></example>
public sealed class NotificationOutboxPolicy
{
    /// <summary>Encrypt newly queued messages and attachments with the host's active encryption key.</summary>
    /// <example><code>options.EncryptContent = true;</code></example>
    public bool EncryptContent { get; set; }

    /// <summary>Use the shared queue to signal work after a commit.</summary>
    /// <example><code>options.Immediate = true;</code></example>
    public bool Immediate { get; set; }

    /// <summary>Run configured retention before starting periodic delivery.</summary>
    /// <example><code>options.StartupRetention = true;</code></example>
    public bool StartupRetention { get; set; }

    /// <summary>The delay after application startup before delivery and retention can begin.</summary>
    /// <example><code>options.StartupDelay = TimeSpan.FromSeconds(10);</code></example>
    public TimeSpan StartupDelay { get; set; }

    /// <summary>The bounded number of pending wake requests.</summary>
    /// <example><code>options.WakeCapacity = 32;</code></example>
    public int WakeCapacity { get; set; } = 32;

    /// <summary>The maximum number of rows per sweep.</summary>
    /// <example><code>options.BatchSize = 100;</code></example>
    public int BatchSize { get; set; } = 100;

    /// <summary>The maximum number of attempts including the original attempt.</summary>
    /// <example><code>options.MaxAttempts = 3;</code></example>
    public int MaxAttempts { get; set; } = 3;

    /// <summary>The polling interval.</summary>
    /// <example><code>options.Interval = TimeSpan.FromSeconds(30);</code></example>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The transport attempt timeout.</summary>
    /// <example><code>options.AttemptTimeout = TimeSpan.FromSeconds(30);</code></example>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The length of each renewable claim.</summary>
    /// <example><code>options.LeaseDuration = TimeSpan.FromMinutes(5);</code></example>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>The base delay used for exponential backoff.</summary>
    /// <example><code>options.RetryDelay = TimeSpan.FromSeconds(30);</code></example>
    public TimeSpan RetryDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>The age after completion when an eligible item can be archived.</summary>
    /// <example><code>options.ArchiveAfter = TimeSpan.FromDays(7);</code></example>
    public TimeSpan? ArchiveAfter { get; set; }

    /// <summary>The age after archiving when an item can be purged.</summary>
    /// <example><code>options.PurgeAfter = TimeSpan.FromDays(30);</code></example>
    public TimeSpan? PurgeAfter { get; set; }
}
