// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Applies explicit fluent storage configuration after appsettings.</summary>
/// <param name="options">The effective options.</param>
/// <example><code>builder.Retention(TimeSpan.FromDays(7));</code></example>
public sealed class MetricsStorageOptionsBuilder(MetricsStorageOptions options)
{
    /// <summary>Sets the delay between background flush cycles.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.FlushInterval(TimeSpan.FromSeconds(10));</code></example>
    public MetricsStorageOptionsBuilder FlushInterval(TimeSpan value)
    {
        options.FlushInterval = value;
        options.RememberExplicit("FlushInterval", target => target.FlushInterval = value);
        return this;
    }

    /// <summary>Sets the lifetime measured from original observation time.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.Retention(TimeSpan.FromDays(7));</code></example>
    public MetricsStorageOptionsBuilder Retention(TimeSpan value)
    {
        options.Retention = value;
        options.RememberExplicit("Retention", target => target.Retention = value);
        return this;
    }

    /// <summary>Sets the maintenance interval.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.SweepInterval(TimeSpan.FromMinutes(5));</code></example>
    public MetricsStorageOptionsBuilder SweepInterval(TimeSpan value)
    {
        options.SweepInterval = value;
        options.RememberExplicit("SweepInterval", target => target.SweepInterval = value);
        return this;
    }

    /// <summary>Sets the existing graph capture resolution.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.CaptureInterval(TimeSpan.FromSeconds(1));</code></example>
    public MetricsStorageOptionsBuilder CaptureInterval(TimeSpan value)
    {
        options.CaptureInterval = value;
        options.RememberExplicit("CaptureInterval", target => target.CaptureInterval = value);
        return this;
    }

    /// <summary>Sets the charged queue and in-flight record limit.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.QueueCapacity(8192);</code></example>
    public MetricsStorageOptionsBuilder QueueCapacity(int value)
    {
        options.QueueCapacity = value;
        options.RememberExplicit("QueueCapacity", target => target.QueueCapacity = value);
        return this;
    }

    /// <summary>Sets the charged queue byte limit.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.QueueBytes(67108864);</code></example>
    public MetricsStorageOptionsBuilder QueueBytes(long value)
    {
        options.QueueBytes = value;
        options.RememberExplicit("QueueBytes", target => target.QueueBytes = value);
        return this;
    }

    /// <summary>Sets the maximum write batch records.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.BatchSize(512);</code></example>
    public MetricsStorageOptionsBuilder BatchSize(int value)
    {
        options.BatchSize = value;
        options.RememberExplicit("BatchSize", target => target.BatchSize = value);
        return this;
    }

    /// <summary>Sets the maximum write batch bytes.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.BatchBytes(4194304);</code></example>
    public MetricsStorageOptionsBuilder BatchBytes(long value)
    {
        options.BatchBytes = value;
        options.RememberExplicit("BatchBytes", target => target.BatchBytes = value);
        return this;
    }

    /// <summary>Sets the maximum encoded envelope size.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MaximumRecordBytes(1048576);</code></example>
    public MetricsStorageOptionsBuilder MaximumRecordBytes(int value)
    {
        options.MaximumRecordBytes = value;
        options.RememberExplicit("MaximumRecordBytes", target => target.MaximumRecordBytes = value);
        return this;
    }

    /// <summary>Sets the maximum examined query page records.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.ReadPageSize(256);</code></example>
    public MetricsStorageOptionsBuilder ReadPageSize(int value)
    {
        options.ReadPageSize = value;
        options.RememberExplicit("ReadPageSize", target => target.ReadPageSize = value);
        return this;
    }

    /// <summary>Sets the maximum returned query payload bytes.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.ReadPageBytes(4194304);</code></example>
    public MetricsStorageOptionsBuilder ReadPageBytes(long value)
    {
        options.ReadPageBytes = value;
        options.RememberExplicit("ReadPageBytes", target => target.ReadPageBytes = value);
        return this;
    }

    /// <summary>Sets the recent graph point limit.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.HistoryPoints(900);</code></example>
    public MetricsStorageOptionsBuilder HistoryPoints(int value)
    {
        options.HistoryPoints = value;
        options.RememberExplicit("HistoryPoints", target => target.HistoryPoints = value);
        return this;
    }

    /// <summary>Sets the provider command deadline.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.CommandTimeout(TimeSpan.FromSeconds(10));</code></example>
    public MetricsStorageOptionsBuilder CommandTimeout(TimeSpan value)
    {
        options.CommandTimeout = value;
        options.RememberExplicit("CommandTimeout", target => target.CommandTimeout = value);
        return this;
    }

    /// <summary>Sets the deadline for a restore attempt.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.StartupRestoreTimeout(TimeSpan.FromSeconds(10));</code></example>
    public MetricsStorageOptionsBuilder StartupRestoreTimeout(TimeSpan value)
    {
        options.StartupRestoreTimeout = value;
        options.RememberExplicit("StartupRestoreTimeout", target => target.StartupRestoreTimeout = value);
        return this;
    }

    /// <summary>Sets the final drain deadline.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.ShutdownTimeout(TimeSpan.FromSeconds(10));</code></example>
    public MetricsStorageOptionsBuilder ShutdownTimeout(TimeSpan value)
    {
        options.ShutdownTimeout = value;
        options.RememberExplicit("ShutdownTimeout", target => target.ShutdownTimeout = value);
        return this;
    }

    /// <summary>Sets the first retry delay.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.RetryInitialDelay(TimeSpan.FromSeconds(1));</code></example>
    public MetricsStorageOptionsBuilder RetryInitialDelay(TimeSpan value)
    {
        options.RetryInitialDelay = value;
        options.RememberExplicit("RetryInitialDelay", target => target.RetryInitialDelay = value);
        return this;
    }

    /// <summary>Sets the retry delay ceiling.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.RetryMaximumDelay(TimeSpan.FromSeconds(30));</code></example>
    public MetricsStorageOptionsBuilder RetryMaximumDelay(TimeSpan value)
    {
        options.RetryMaximumDelay = value;
        options.RememberExplicit("RetryMaximumDelay", target => target.RetryMaximumDelay = value);
        return this;
    }

    /// <summary>Sets the maximum maintenance candidate count.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.SweepBatchSize(1000);</code></example>
    public MetricsStorageOptionsBuilder SweepBatchSize(int value)
    {
        options.SweepBatchSize = value;
        options.RememberExplicit("SweepBatchSize", target => target.SweepBatchSize = value);
        return this;
    }

    /// <summary>Sets the maximum batches per maintenance invocation.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.SweepMaxBatches(10);</code></example>
    public MetricsStorageOptionsBuilder SweepMaxBatches(int value)
    {
        options.SweepMaxBatches = value;
        options.RememberExplicit("SweepMaxBatches", target => target.SweepMaxBatches = value);
        return this;
    }

    /// <summary>Sets the bounded maintenance cycle budget.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.SweepWorkBudget(TimeSpan.FromSeconds(1));</code></example>
    public MetricsStorageOptionsBuilder SweepWorkBudget(TimeSpan value)
    {
        options.SweepWorkBudget = value;
        options.RememberExplicit("SweepWorkBudget", target => target.SweepWorkBudget = value);
        return this;
    }

    /// <summary>Sets the backlog continuation delay.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.SweepContinuationDelay(TimeSpan.FromSeconds(1));</code></example>
    public MetricsStorageOptionsBuilder SweepContinuationDelay(TimeSpan value)
    {
        options.SweepContinuationDelay = value;
        options.RememberExplicit("SweepContinuationDelay", target => target.SweepContinuationDelay = value);
        return this;
    }

    /// <summary>Sets the initial maintenance delay.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.SweepStartupDelay(TimeSpan.FromSeconds(15));</code></example>
    public MetricsStorageOptionsBuilder SweepStartupDelay(TimeSpan value)
    {
        options.SweepStartupDelay = value;
        options.RememberExplicit("SweepStartupDelay", target => target.SweepStartupDelay = value);
        return this;
    }

    /// <summary>Sets the default memory retention record ceiling.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MemoryMaximumRecords(1000000);</code></example>
    public MetricsStorageOptionsBuilder MemoryMaximumRecords(int value)
    {
        options.MemoryMaximumRecords = value;
        options.RememberExplicit("MemoryMaximumRecords", target => target.MemoryMaximumRecords = value);
        return this;
    }

    /// <summary>Sets the default memory retention accounting ceiling.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MemoryMaximumBytes(268435456);</code></example>
    public MetricsStorageOptionsBuilder MemoryMaximumBytes(long value)
    {
        options.MemoryMaximumBytes = value;
        options.RememberExplicit("MemoryMaximumBytes", target => target.MemoryMaximumBytes = value);
        return this;
    }

    /// <summary>Sets whether background metrics storage is enabled.</summary>
    /// <param name="value">The explicit value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.Enabled(true);</code></example>
    public MetricsStorageOptionsBuilder Enabled(bool value)
    {
        options.Enabled = value;
        options.RememberExplicit("Enabled", target => target.Enabled = value);
        return this;
    }

    /// <summary>The process writer lease lifetime.</summary>
    /// <example><code>builder.WriterLeaseDuration(TimeSpan.FromSeconds(60));</code></example>
    public MetricsStorageOptionsBuilder WriterLeaseDuration(TimeSpan value)
    {
        options.WriterLeaseDuration = value;
        options.RememberExplicit(nameof(options.WriterLeaseDuration), target => target.WriterLeaseDuration = value);
        return this;
    }

    /// <summary>The maximum delay between process lease renewals.</summary>
    /// <example><code>builder.WriterRenewInterval(TimeSpan.FromSeconds(20));</code></example>
    public MetricsStorageOptionsBuilder WriterRenewInterval(TimeSpan value)
    {
        options.WriterRenewInterval = value;
        options.RememberExplicit(nameof(options.WriterRenewInterval), target => target.WriterRenewInterval = value);
        return this;
    }

    /// <summary>The shared-resource collector lease lifetime.</summary>
    /// <example><code>builder.ResourceLeaseDuration(TimeSpan.FromSeconds(30));</code></example>
    public MetricsStorageOptionsBuilder ResourceLeaseDuration(TimeSpan value)
    {
        options.ResourceLeaseDuration = value;
        options.RememberExplicit(nameof(options.ResourceLeaseDuration), target => target.ResourceLeaseDuration = value);
        return this;
    }

    /// <summary>The maximum delay between resource lease renewals.</summary>
    /// <example><code>builder.ResourceRenewInterval(TimeSpan.FromSeconds(10));</code></example>
    public MetricsStorageOptionsBuilder ResourceRenewInterval(TimeSpan value)
    {
        options.ResourceRenewInterval = value;
        options.RememberExplicit(nameof(options.ResourceRenewInterval), target => target.ResourceRenewInterval = value);
        return this;
    }

    /// <summary>The fresh lifetime of a bounded durable view cache.</summary>
    /// <example><code>builder.QueryCacheDuration(TimeSpan.FromSeconds(1));</code></example>
    public MetricsStorageOptionsBuilder QueryCacheDuration(TimeSpan value)
    {
        options.QueryCacheDuration = value;
        options.RememberExplicit(nameof(options.QueryCacheDuration), target => target.QueryCacheDuration = value);
        return this;
    }

    /// <summary>The maximum retained view cache entries.</summary>
    /// <example><code>builder.QueryCacheEntries(128);</code></example>
    public MetricsStorageOptionsBuilder QueryCacheEntries(int value)
    {
        options.QueryCacheEntries = value;
        options.RememberExplicit(nameof(options.QueryCacheEntries), target => target.QueryCacheEntries = value);
        return this;
    }

    /// <summary>The maximum accounted view cache bytes.</summary>
    /// <example><code>builder.QueryCacheBytes(16777216);</code></example>
    public MetricsStorageOptionsBuilder QueryCacheBytes(long value)
    {
        options.QueryCacheBytes = value;
        options.RememberExplicit(nameof(options.QueryCacheBytes), target => target.QueryCacheBytes = value);
        return this;
    }

    /// <summary>The shared page budget of one view query.</summary>
    /// <example><code>builder.QueryMaxPages(64);</code></example>
    public MetricsStorageOptionsBuilder QueryMaxPages(int value)
    {
        options.QueryMaxPages = value;
        options.RememberExplicit(nameof(options.QueryMaxPages), target => target.QueryMaxPages = value);
        return this;
    }

    /// <summary>The maximum admitted chart series.</summary>
    /// <example><code>builder.QueryMaxSeries(64);</code></example>
    public MetricsStorageOptionsBuilder QueryMaxSeries(int value)
    {
        options.QueryMaxSeries = value;
        options.RememberExplicit(nameof(options.QueryMaxSeries), target => target.QueryMaxSeries = value);
        return this;
    }

    /// <summary>The maximum rows in one metadata catalog page.</summary>
    /// <example><code>builder.NodePageSize(200);</code></example>
    public MetricsStorageOptionsBuilder NodePageSize(int value)
    {
        options.NodePageSize = value;
        options.RememberExplicit(nameof(options.NodePageSize), target => target.NodePageSize = value);
        return this;
    }

}
