// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Configures usage collection through the storage feature's fluent builder.</summary>
/// <param name="options">The feature-owned settings.</param>
/// <example><code>builder.Enabled(true).Interval(TimeSpan.FromSeconds(30));</code></example>
public sealed class StorageUsageCollectionOptionsBuilder(StorageUsageCollectionOptions options)
{
    private readonly StorageUsageCollectionOptions options = options ?? throw new ArgumentNullException(nameof(options));

    /// <summary>Enables background usage collection.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.Enabled(true);</code></example>
    public StorageUsageCollectionOptionsBuilder Enabled(bool value)
    {
        this.options.Enabled = value;
        return this;
    }

    /// <summary>Sets the delay between completed collection cycles.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.Interval(TimeSpan.FromSeconds(30));</code></example>
    public StorageUsageCollectionOptionsBuilder Interval(TimeSpan value)
    {
        this.options.Interval = value;
        return this;
    }

    /// <summary>Sets the delay after host startup before collection.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.StartupDelay(TimeSpan.FromSeconds(30));</code></example>
    public StorageUsageCollectionOptionsBuilder StartupDelay(TimeSpan value)
    {
        this.options.StartupDelay = value;
        return this;
    }

    /// <summary>Sets the total deadline for one physical feature store.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.CollectionTimeout(TimeSpan.FromSeconds(10));</code></example>
    public StorageUsageCollectionOptionsBuilder CollectionTimeout(TimeSpan value)
    {
        this.options.CollectionTimeout = value;
        return this;
    }

    /// <summary>Sets the maximum age of retained history.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.HistoryRetention(TimeSpan.FromHours(24));</code></example>
    public StorageUsageCollectionOptionsBuilder HistoryRetention(TimeSpan value)
    {
        this.options.HistoryRetention = value;
        return this;
    }

    /// <summary>Bounds scope histories across one feature in this process.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MaxScopesPerFeature(1000);</code></example>
    public StorageUsageCollectionOptionsBuilder MaxScopesPerFeature(int value)
    {
        this.options.MaxScopesPerFeature = value;
        return this;
    }

    /// <summary>Bounds retained points for each scope and feature total.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MaxSamplesPerScope(512);</code></example>
    public StorageUsageCollectionOptionsBuilder MaxSamplesPerScope(int value)
    {
        this.options.MaxSamplesPerScope = value;
        return this;
    }

    /// <summary>Sets the target metadata page sample size.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.TargetSamplePages(32);</code></example>
    public StorageUsageCollectionOptionsBuilder TargetSamplePages(int value)
    {
        this.options.TargetSamplePages = value;
        return this;
    }

    /// <summary>Bounds accepted records in one metadata sample.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MaxSampleRows(4096);</code></example>
    public StorageUsageCollectionOptionsBuilder MaxSampleRows(int value)
    {
        this.options.MaxSampleRows = value;
        return this;
    }

    /// <summary>Bounds metadata bytes retained from a sample.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MaxSampleMetadataBytes(2097152);</code></example>
    public StorageUsageCollectionOptionsBuilder MaxSampleMetadataBytes(int value)
    {
        this.options.MaxSampleMetadataBytes = value;
        return this;
    }

    /// <summary>Sets the minimum observations for a scope estimate.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MinimumScopeSampleCount(8);</code></example>
    public StorageUsageCollectionOptionsBuilder MinimumScopeSampleCount(int value)
    {
        this.options.MinimumScopeSampleCount = value;
        return this;
    }

    /// <summary>Sets the maximum lock wait for a collection statement.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.LockTimeout(TimeSpan.FromMilliseconds(100));</code></example>
    public StorageUsageCollectionOptionsBuilder LockTimeout(TimeSpan value)
    {
        this.options.LockTimeout = value;
        return this;
    }

    /// <summary>Bounds the additional random startup offset.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.StartupJitter(TimeSpan.FromSeconds(10));</code></example>
    public StorageUsageCollectionOptionsBuilder StartupJitter(TimeSpan value)
    {
        this.options.StartupJitter = value;
        return this;
    }

    /// <summary>Caps native page-sampling percentages below a full traversal.</summary>
    /// <param name="value">The configured value.</param>
    /// <returns>The same builder.</returns>
    /// <example><code>builder.MaxSamplePercent(50);</code></example>
    public StorageUsageCollectionOptionsBuilder MaxSamplePercent(double value)
    {
        this.options.MaxSamplePercent = value;
        return this;
    }

}
