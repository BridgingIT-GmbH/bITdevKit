// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Configures the settings common to both monitoring scopes.</summary>
/// <example><code>builder.WithInstanceMetrics(m => m.Enabled());</code></example>
public abstract class DatabaseMetricsBuilder<TBuilder>(DatabaseMetricsOptions options)
    where TBuilder : DatabaseMetricsBuilder<TBuilder>
{
    /// <summary>Gets the settings including explicit overrides.</summary>
    /// <example><code>var settings = builder.Options.Validate();</code></example>
    public DatabaseMetricsOptions Options { get; private set; } = options;

    /// <summary>Enables or disables this registration.</summary>
    /// <example><code>builder.Enabled(false);</code></example>
    public TBuilder Enabled(bool enabled = true) => this.Apply(this.Options with { Enabled = enabled });

    /// <summary>Sets the CPU and I/O cadence.</summary>
    /// <example><code>builder.CollectionInterval(TimeSpan.FromMinutes(1));</code></example>
    public TBuilder CollectionInterval(TimeSpan interval) => this.Apply(this.Options with { CollectionInterval = interval });

    /// <summary>Sets one budget for opening and all due reads.</summary>
    /// <example><code>builder.CollectionTimeout(TimeSpan.FromSeconds(2));</code></example>
    public TBuilder CollectionTimeout(TimeSpan timeout) => this.Apply(this.Options with { CollectionTimeout = timeout });

    /// <summary>Uses the same stable identity for different aliases of an engine or SQLite host.</summary>
    /// <example><code>builder.InstanceIdentity("reporting");</code></example>
    public TBuilder InstanceIdentity(string identity) => this.Apply(this.Options with { InstanceIdentity = identity });

    /// <summary>Sets the public dashboard label.</summary>
    /// <example><code>builder.DisplayName("Reporting");</code></example>
    public TBuilder DisplayName(string name) => this.Apply(this.Options with { DisplayName = name });

    /// <summary>Replaces the immutable settings of this builder.</summary>
    /// <example><code>return this.Apply(settings);</code></example>
    protected TBuilder Apply(DatabaseMetricsOptions settings)
    {
        this.Options = settings;
        return (TBuilder)this;
    }
}

/// <summary>Configures one physical database.</summary>
/// <example><code>builder.WithDatabaseMetrics(m => m.DisplayName("Catalog"));</code></example>
public sealed class DatabaseMetricsOptionsBuilder(DatabaseMetricsOptions options)
    : DatabaseMetricsBuilder<DatabaseMetricsOptionsBuilder>(options)
{
    /// <summary>Sets the independent database size cadence.</summary>
    /// <example><code>builder.SizeInterval(TimeSpan.FromMinutes(10));</code></example>
    public DatabaseMetricsOptionsBuilder SizeInterval(TimeSpan interval) => this.Apply(this.Options with { SizeInterval = interval });

    /// <summary>Overrides the catalog or file identity under its parent resource.</summary>
    /// <example><code>builder.DatabaseIdentity("inventory");</code></example>
    public DatabaseMetricsOptionsBuilder DatabaseIdentity(string identity) => this.Apply(this.Options with { DatabaseIdentity = identity });
}

/// <summary>Configures measurements shared by all databases on one engine.</summary>
/// <example><code>builder.WithInstanceMetrics(m => m.CollectionInterval(TimeSpan.FromSeconds(15)));</code></example>
public sealed class InstanceMetricsOptionsBuilder(DatabaseMetricsOptions options)
    : DatabaseMetricsBuilder<InstanceMetricsOptionsBuilder>(options)
{
    /// <summary>Caps the online SQL Server scheduler count at a known CPU quota. If the count is unavailable, the quota supplies the capacity.</summary>
    /// <example><code>builder.WithInstanceMetrics(m => m.CpuCapacityCores(1.5));</code></example>
    public InstanceMetricsOptionsBuilder CpuCapacityCores(double cores) => this.Apply(this.Options with { CpuCapacityCores = cores });
}
