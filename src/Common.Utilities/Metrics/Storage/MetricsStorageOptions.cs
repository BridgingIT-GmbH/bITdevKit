// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Configures bounded capture, persistence, restore, and retention.</summary>
/// <example><code>var options = new MetricsStorageOptions { Retention = TimeSpan.FromDays(7) };</code></example>
public sealed class MetricsStorageOptions
{
    private readonly Dictionary<string, Action<MetricsStorageOptions>> assignments = new(StringComparer.Ordinal);
    private bool frozen;
    private TimeSpan flushInterval = TimeSpan.FromSeconds(10);
    private TimeSpan retention = TimeSpan.FromDays(7);
    private TimeSpan sweepInterval = TimeSpan.FromMinutes(5);
    private TimeSpan captureInterval = TimeSpan.FromSeconds(1);
    private int queueCapacity = 8192;
    private long queueBytes = 67108864;
    private int batchSize = 512;
    private long batchBytes = 4194304;
    private int maximumRecordBytes = 1048576;
    private int readPageSize = 256;
    private long readPageBytes = 4194304;
    private int historyPoints = 900;
    private TimeSpan commandTimeout = TimeSpan.FromSeconds(10);
    private TimeSpan startupRestoreTimeout = TimeSpan.FromSeconds(10);
    private TimeSpan shutdownTimeout = TimeSpan.FromSeconds(10);
    private TimeSpan retryInitialDelay = TimeSpan.FromSeconds(1);
    private TimeSpan retryMaximumDelay = TimeSpan.FromSeconds(30);
    private int sweepBatchSize = 1000;
    private int sweepMaxBatches = 10;
    private TimeSpan sweepWorkBudget = TimeSpan.FromSeconds(1);
    private TimeSpan sweepContinuationDelay = TimeSpan.FromSeconds(1);
    private TimeSpan sweepStartupDelay = TimeSpan.FromSeconds(15);
    private int memoryMaximumRecords = 1000000;
    private long memoryMaximumBytes = 268435456;
    private bool enabled = true;

    private TimeSpan writerLeaseDuration = TimeSpan.FromSeconds(60);

    /// <summary>The process writer lease lifetime.</summary>
    /// <example><code>var value = options.WriterLeaseDuration;</code></example>
    public TimeSpan WriterLeaseDuration
    {
        get => this.writerLeaseDuration;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.writerLeaseDuration = value;
        }
    }

    private TimeSpan writerRenewInterval = TimeSpan.FromSeconds(20);

    /// <summary>The maximum delay between process lease renewals.</summary>
    /// <example><code>var value = options.WriterRenewInterval;</code></example>
    public TimeSpan WriterRenewInterval
    {
        get => this.writerRenewInterval;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.writerRenewInterval = value;
        }
    }

    private TimeSpan resourceLeaseDuration = TimeSpan.FromSeconds(30);

    /// <summary>The shared-resource collector lease lifetime.</summary>
    /// <example><code>var value = options.ResourceLeaseDuration;</code></example>
    public TimeSpan ResourceLeaseDuration
    {
        get => this.resourceLeaseDuration;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.resourceLeaseDuration = value;
        }
    }

    private TimeSpan resourceRenewInterval = TimeSpan.FromSeconds(10);

    /// <summary>The maximum delay between resource lease renewals.</summary>
    /// <example><code>var value = options.ResourceRenewInterval;</code></example>
    public TimeSpan ResourceRenewInterval
    {
        get => this.resourceRenewInterval;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.resourceRenewInterval = value;
        }
    }

    private TimeSpan queryCacheDuration = TimeSpan.FromSeconds(1);

    /// <summary>The fresh lifetime of a bounded durable view cache.</summary>
    /// <example><code>var value = options.QueryCacheDuration;</code></example>
    public TimeSpan QueryCacheDuration
    {
        get => this.queryCacheDuration;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.queryCacheDuration = value;
        }
    }

    private int queryCacheEntries = 128;

    /// <summary>The maximum retained view cache entries.</summary>
    /// <example><code>var value = options.QueryCacheEntries;</code></example>
    public int QueryCacheEntries
    {
        get => this.queryCacheEntries;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.queryCacheEntries = value;
        }
    }

    private long queryCacheBytes = 16777216;

    /// <summary>The maximum accounted view cache bytes.</summary>
    /// <example><code>var value = options.QueryCacheBytes;</code></example>
    public long QueryCacheBytes
    {
        get => this.queryCacheBytes;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.queryCacheBytes = value;
        }
    }

    private int queryMaxPages = 64;

    /// <summary>The shared page budget of one view query.</summary>
    /// <example><code>var value = options.QueryMaxPages;</code></example>
    public int QueryMaxPages
    {
        get => this.queryMaxPages;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.queryMaxPages = value;
        }
    }

    private int queryMaxSeries = 64;

    /// <summary>The maximum admitted chart series.</summary>
    /// <example><code>var value = options.QueryMaxSeries;</code></example>
    public int QueryMaxSeries
    {
        get => this.queryMaxSeries;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.queryMaxSeries = value;
        }
    }

    private int nodePageSize = 200;

    /// <summary>The maximum rows in one metadata catalog page.</summary>
    /// <example><code>var value = options.NodePageSize;</code></example>
    public int NodePageSize
    {
        get => this.nodePageSize;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.nodePageSize = value;
        }
    }

    /// <summary>The delay between background flush cycles.</summary>
    /// <example><code>var value = options.FlushInterval;</code></example>
    public TimeSpan FlushInterval
    {
        get => this.flushInterval;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.flushInterval = value;
        }
    }

    /// <summary>The lifetime measured from original observation time.</summary>
    /// <example><code>var value = options.Retention;</code></example>
    public TimeSpan Retention
    {
        get => this.retention;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.retention = value;
        }
    }

    /// <summary>The maintenance interval.</summary>
    /// <example><code>var value = options.SweepInterval;</code></example>
    public TimeSpan SweepInterval
    {
        get => this.sweepInterval;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.sweepInterval = value;
        }
    }

    /// <summary>The existing graph capture resolution.</summary>
    /// <example><code>var value = options.CaptureInterval;</code></example>
    public TimeSpan CaptureInterval
    {
        get => this.captureInterval;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.captureInterval = value;
        }
    }

    /// <summary>The charged queue and in-flight record limit.</summary>
    /// <example><code>var value = options.QueueCapacity;</code></example>
    public int QueueCapacity
    {
        get => this.queueCapacity;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.queueCapacity = value;
        }
    }

    /// <summary>The charged queue byte limit.</summary>
    /// <example><code>var value = options.QueueBytes;</code></example>
    public long QueueBytes
    {
        get => this.queueBytes;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.queueBytes = value;
        }
    }

    /// <summary>The maximum write batch records.</summary>
    /// <example><code>var value = options.BatchSize;</code></example>
    public int BatchSize
    {
        get => this.batchSize;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.batchSize = value;
        }
    }

    /// <summary>The maximum write batch bytes.</summary>
    /// <example><code>var value = options.BatchBytes;</code></example>
    public long BatchBytes
    {
        get => this.batchBytes;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.batchBytes = value;
        }
    }

    /// <summary>The maximum encoded envelope size.</summary>
    /// <example><code>var value = options.MaximumRecordBytes;</code></example>
    public int MaximumRecordBytes
    {
        get => this.maximumRecordBytes;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.maximumRecordBytes = value;
        }
    }

    /// <summary>The maximum examined query page records.</summary>
    /// <example><code>var value = options.ReadPageSize;</code></example>
    public int ReadPageSize
    {
        get => this.readPageSize;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.readPageSize = value;
        }
    }

    /// <summary>The maximum returned query payload bytes.</summary>
    /// <example><code>var value = options.ReadPageBytes;</code></example>
    public long ReadPageBytes
    {
        get => this.readPageBytes;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.readPageBytes = value;
        }
    }

    /// <summary>The recent graph point limit.</summary>
    /// <example><code>var value = options.HistoryPoints;</code></example>
    public int HistoryPoints
    {
        get => this.historyPoints;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.historyPoints = value;
        }
    }

    /// <summary>The provider command deadline.</summary>
    /// <example><code>var value = options.CommandTimeout;</code></example>
    public TimeSpan CommandTimeout
    {
        get => this.commandTimeout;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.commandTimeout = value;
        }
    }

    /// <summary>The deadline for a restore attempt.</summary>
    /// <example><code>var value = options.StartupRestoreTimeout;</code></example>
    public TimeSpan StartupRestoreTimeout
    {
        get => this.startupRestoreTimeout;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.startupRestoreTimeout = value;
        }
    }

    /// <summary>The final drain deadline.</summary>
    /// <example><code>var value = options.ShutdownTimeout;</code></example>
    public TimeSpan ShutdownTimeout
    {
        get => this.shutdownTimeout;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.shutdownTimeout = value;
        }
    }

    /// <summary>The first retry delay.</summary>
    /// <example><code>var value = options.RetryInitialDelay;</code></example>
    public TimeSpan RetryInitialDelay
    {
        get => this.retryInitialDelay;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.retryInitialDelay = value;
        }
    }

    /// <summary>The retry delay ceiling.</summary>
    /// <example><code>var value = options.RetryMaximumDelay;</code></example>
    public TimeSpan RetryMaximumDelay
    {
        get => this.retryMaximumDelay;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.retryMaximumDelay = value;
        }
    }

    /// <summary>The maximum maintenance candidate count.</summary>
    /// <example><code>var value = options.SweepBatchSize;</code></example>
    public int SweepBatchSize
    {
        get => this.sweepBatchSize;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.sweepBatchSize = value;
        }
    }

    /// <summary>The maximum batches per maintenance invocation.</summary>
    /// <example><code>var value = options.SweepMaxBatches;</code></example>
    public int SweepMaxBatches
    {
        get => this.sweepMaxBatches;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.sweepMaxBatches = value;
        }
    }

    /// <summary>The bounded maintenance cycle budget.</summary>
    /// <example><code>var value = options.SweepWorkBudget;</code></example>
    public TimeSpan SweepWorkBudget
    {
        get => this.sweepWorkBudget;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.sweepWorkBudget = value;
        }
    }

    /// <summary>The backlog continuation delay.</summary>
    /// <example><code>var value = options.SweepContinuationDelay;</code></example>
    public TimeSpan SweepContinuationDelay
    {
        get => this.sweepContinuationDelay;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.sweepContinuationDelay = value;
        }
    }

    /// <summary>The initial maintenance delay.</summary>
    /// <example><code>var value = options.SweepStartupDelay;</code></example>
    public TimeSpan SweepStartupDelay
    {
        get => this.sweepStartupDelay;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.sweepStartupDelay = value;
        }
    }

    /// <summary>The default memory retention record ceiling.</summary>
    /// <example><code>var value = options.MemoryMaximumRecords;</code></example>
    public int MemoryMaximumRecords
    {
        get => this.memoryMaximumRecords;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.memoryMaximumRecords = value;
        }
    }

    /// <summary>The default memory retention accounting ceiling.</summary>
    /// <example><code>var value = options.MemoryMaximumBytes;</code></example>
    public long MemoryMaximumBytes
    {
        get => this.memoryMaximumBytes;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.memoryMaximumBytes = value;
        }
    }

    /// <summary>The initial background storage state; runtime controls can enable or pause provider work later.</summary>
    /// <example><code>var value = options.Enabled;</code></example>
    public bool Enabled
    {
        get => this.enabled;
        set
        {
            if (this.frozen) throw new InvalidOperationException("Metrics storage configuration is frozen.");
            this.enabled = value;
        }
    }

    /// <summary>Validates and freezes startup configuration before persistence begins.</summary>
    /// <returns>The same frozen options instance.</returns>
    /// <example><code>var policies = options.Freeze();</code></example>
    public MetricsStorageOptions Freeze()
    {
        this.Validate();
        this.frozen = true;
        return this;
    }

    /// <summary>Tracks a fluent assignment so ensure/configuration calls cannot replace it.</summary>
    /// <example><code>options.RememberExplicit("Retention", target => target.Retention = value);</code></example>
    public void RememberExplicit(string name, Action<MetricsStorageOptions> assignment) => this.assignments[name] = assignment;

    /// <summary>Reapplies previously explicit fluent settings after a configuration overlay.</summary>
    /// <example><code>options.ApplyExplicit();</code></example>
    public void ApplyExplicit()
    {
        foreach (var assignment in this.assignments.Values) assignment(this);
    }

    /// <summary>Rejects invalid or inconsistent resource and timer bounds.</summary>
    /// <example><code>options.Validate();</code></example>
    public void Validate()
    {
        if (this.WriterLeaseDuration <= TimeSpan.Zero || this.WriterLeaseDuration.TotalMilliseconds >= uint.MaxValue || this.WriterRenewInterval <= TimeSpan.Zero || this.WriterRenewInterval >= this.WriterLeaseDuration / 2
            || this.ResourceLeaseDuration <= TimeSpan.Zero || this.ResourceLeaseDuration.TotalMilliseconds >= uint.MaxValue || this.ResourceRenewInterval <= TimeSpan.Zero || this.ResourceRenewInterval >= this.ResourceLeaseDuration / 2
            || this.QueryCacheDuration <= TimeSpan.Zero || this.QueryCacheDuration > TimeSpan.FromSeconds(10) || this.QueryCacheEntries <= 0 || this.QueryCacheBytes <= 0 || this.QueryMaxPages <= 0 || this.QueryMaxSeries <= 0 || this.NodePageSize <= 0 || this.NodePageSize > 256)
            throw new ArgumentOutOfRangeException(nameof(this.WriterLeaseDuration), "Invalid lease or bounded query limits.");
        if (this.FlushInterval <= TimeSpan.Zero || this.FlushInterval.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.FlushInterval));
        if (this.Retention <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(this.Retention));
        if (this.SweepInterval <= TimeSpan.Zero || this.SweepInterval.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.SweepInterval));
        if (this.CaptureInterval <= TimeSpan.Zero || this.CaptureInterval.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.CaptureInterval));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.QueueCapacity, nameof(this.QueueCapacity));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.QueueBytes, nameof(this.QueueBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.BatchSize, nameof(this.BatchSize));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.BatchBytes, nameof(this.BatchBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.MaximumRecordBytes, nameof(this.MaximumRecordBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.ReadPageSize, nameof(this.ReadPageSize));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.ReadPageBytes, nameof(this.ReadPageBytes));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.HistoryPoints, nameof(this.HistoryPoints));
        if (this.CommandTimeout <= TimeSpan.Zero || this.CommandTimeout.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.CommandTimeout));
        if (this.StartupRestoreTimeout <= TimeSpan.Zero || this.StartupRestoreTimeout.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.StartupRestoreTimeout));
        if (this.ShutdownTimeout <= TimeSpan.Zero || this.ShutdownTimeout.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.ShutdownTimeout));
        if (this.RetryInitialDelay <= TimeSpan.Zero || this.RetryInitialDelay.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.RetryInitialDelay));
        if (this.RetryMaximumDelay <= TimeSpan.Zero || this.RetryMaximumDelay.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.RetryMaximumDelay));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.SweepBatchSize, nameof(this.SweepBatchSize));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.SweepMaxBatches, nameof(this.SweepMaxBatches));
        if (this.SweepWorkBudget <= TimeSpan.Zero || this.SweepWorkBudget.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.SweepWorkBudget));
        if (this.SweepContinuationDelay <= TimeSpan.Zero || this.SweepContinuationDelay.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.SweepContinuationDelay));
        if (this.SweepStartupDelay < TimeSpan.Zero || this.SweepStartupDelay.TotalMilliseconds >= uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(this.SweepStartupDelay));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.MemoryMaximumRecords, nameof(this.MemoryMaximumRecords));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(this.MemoryMaximumBytes, nameof(this.MemoryMaximumBytes));
        if (this.CaptureInterval != TimeSpan.FromSeconds(1) || this.ReadPageSize > 256 || this.BatchSize > this.QueueCapacity || this.MaximumRecordBytes > this.BatchBytes || this.BatchBytes > this.QueueBytes || this.MaximumRecordBytes > this.ReadPageBytes || this.RetryInitialDelay > this.RetryMaximumDelay)
            throw new ArgumentException("Inconsistent metrics storage resource bounds.");
    }
}
