// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Configures bounded usage collection independently of item operations and retention.</summary>
/// <example><code>var options = new StorageUsageCollectionOptions { Interval = TimeSpan.FromSeconds(30) };</code></example>
public sealed class StorageUsageCollectionOptions
{
    /// <summary>Enables background usage collection.</summary>
    /// <example><code>options.Enabled = true;</code></example>
    public bool Enabled { get; set; } = true;

    /// <summary>Sets the delay between completed collection cycles.</summary>
    /// <example><code>options.Interval = TimeSpan.FromSeconds(30);</code></example>
    public TimeSpan Interval { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Sets the delay after host startup before collection.</summary>
    /// <example><code>options.StartupDelay = TimeSpan.FromSeconds(30);</code></example>
    public TimeSpan StartupDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Sets the total deadline for one physical feature store.</summary>
    /// <example><code>options.CollectionTimeout = TimeSpan.FromSeconds(10);</code></example>
    public TimeSpan CollectionTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Sets the maximum age of retained history.</summary>
    /// <example><code>options.HistoryRetention = TimeSpan.FromHours(24);</code></example>
    public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromHours(24);

    /// <summary>Bounds scope histories across one feature in this process.</summary>
    /// <example><code>options.MaxScopesPerFeature = 1000;</code></example>
    public int MaxScopesPerFeature { get; set; } = 1000;

    /// <summary>Bounds retained points for each scope and feature total.</summary>
    /// <example><code>options.MaxSamplesPerScope = 512;</code></example>
    public int MaxSamplesPerScope { get; set; } = 512;

    /// <summary>Sets the target metadata page sample size.</summary>
    /// <example><code>options.TargetSamplePages = 32;</code></example>
    public int TargetSamplePages { get; set; } = 32;

    /// <summary>Bounds accepted records in one metadata sample.</summary>
    /// <example><code>options.MaxSampleRows = 4096;</code></example>
    public int MaxSampleRows { get; set; } = 4096;

    /// <summary>Bounds metadata bytes retained from a sample.</summary>
    /// <example><code>options.MaxSampleMetadataBytes = 2097152;</code></example>
    public int MaxSampleMetadataBytes { get; set; } = 2097152;

    /// <summary>Sets the minimum observations for a scope estimate.</summary>
    /// <example><code>options.MinimumScopeSampleCount = 8;</code></example>
    public int MinimumScopeSampleCount { get; set; } = 8;

    /// <summary>Sets the maximum lock wait for a collection statement.</summary>
    /// <example><code>options.LockTimeout = TimeSpan.FromMilliseconds(100);</code></example>
    public TimeSpan LockTimeout { get; set; } = TimeSpan.FromMilliseconds(100);

    /// <summary>Bounds the additional random startup offset.</summary>
    /// <example><code>options.StartupJitter = TimeSpan.FromSeconds(10);</code></example>
    public TimeSpan StartupJitter { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Caps native page-sampling percentages below a full traversal.</summary>
    /// <example><code>options.MaxSamplePercent = 50;</code></example>
    public double MaxSamplePercent { get; set; } = 50;

    /// <summary>Validates durations and limits before a worker can start.</summary>
    /// <example><code>var valid = options.Validate();</code></example>
    public Result Validate()
    {
        var maximum = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        if (this.Interval <= TimeSpan.Zero || this.Interval > maximum || this.CollectionTimeout <= TimeSpan.Zero || this.CollectionTimeout > maximum ||
            this.LockTimeout <= TimeSpan.Zero || this.LockTimeout > this.CollectionTimeout || this.StartupDelay < TimeSpan.Zero || this.StartupDelay > maximum ||
            this.StartupJitter < TimeSpan.Zero || this.StartupJitter > maximum - this.StartupDelay || this.HistoryRetention <= TimeSpan.Zero ||
            this.MaxScopesPerFeature <= 0 || this.MaxSamplesPerScope <= 0 || this.TargetSamplePages <= 0 || this.MaxSampleRows <= 0 || this.MaxSampleRows == int.MaxValue ||
            this.MaxSampleMetadataBytes <= 0 || this.MinimumScopeSampleCount <= 0 || this.MinimumScopeSampleCount > this.MaxSampleRows ||
            !double.IsFinite(this.MaxSamplePercent) || this.MaxSamplePercent <= 0 || this.MaxSamplePercent >= 100)
        {
            return Result.Failure(new ValidationError("Storage usage durations or sampling/history limits are invalid."));
        }

        return Result.Success();
    }

    /// <summary>Creates a validated copy so later mutations cannot alter a running collection.</summary>
    /// <example><code>var settings = options.Snapshot();</code></example>
    public StorageUsageCollectionOptions Snapshot()
    {
        if (this.Validate().IsFailure)
        {
            throw new ArgumentException("Storage usage configuration is invalid.");
        }

        return (StorageUsageCollectionOptions)this.MemberwiseClone();
    }
}
