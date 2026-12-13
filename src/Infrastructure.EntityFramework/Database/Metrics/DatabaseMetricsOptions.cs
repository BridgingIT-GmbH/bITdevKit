// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework;

/// <summary>Defines startup settings for a database or instance monitor.</summary>
/// <example><code>var options = new DatabaseMetricsOptions { Enabled = false };</code></example>
public sealed record DatabaseMetricsOptions
{
    /// <summary>Enables this registration independently of runtime suspension.</summary>
    /// <example><code>var enabled = options.Enabled;</code></example>
    public bool Enabled { get; init; } = true;

    /// <summary>Sets the time between CPU and I/O attempts.</summary>
    /// <example><code>var seconds = options.CollectionInterval.TotalSeconds;</code></example>
    public TimeSpan CollectionInterval { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Sets the time between database size reads.</summary>
    /// <example><code>var minutes = options.SizeInterval.TotalMinutes;</code></example>
    public TimeSpan SizeInterval { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Limits the full attempt including connection startup.</summary>
    /// <example><code>var timeout = options.CollectionTimeout;</code></example>
    public TimeSpan CollectionTimeout { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>Optionally limits SQL Server's detected CPU capacity to a known quota in logical cores, including fractional cores.</summary>
    /// <example><code>var options = new DatabaseMetricsOptions { CpuCapacityCores = 1.5 };</code></example>
    public double? CpuCapacityCores { get; init; }

    /// <summary>Overrides the database or file component of the physical identity.</summary>
    /// <example><code>var settings = new DatabaseMetricsOptions { DatabaseIdentity = "catalog" };</code></example>
    public string DatabaseIdentity { get; init; }

    /// <summary>Overrides the engine endpoint or SQLite host identity.</summary>
    /// <example><code>var settings = new DatabaseMetricsOptions { InstanceIdentity = "cluster-a" };</code></example>
    public string InstanceIdentity { get; init; }

    /// <summary>Sets a safe public dashboard label.</summary>
    /// <example><code>var settings = new DatabaseMetricsOptions { DisplayName = "Catalog" };</code></example>
    public string DisplayName { get; init; }

    /// <summary>Validates enabled registrations and normalizes explicit identities.</summary>
    /// <example><code>var validated = options.Validate();</code></example>
    public DatabaseMetricsOptions Validate()
    {
        if (!this.Enabled) return this;
        CheckInterval(this.CollectionInterval, nameof(this.CollectionInterval));
        CheckInterval(this.SizeInterval, nameof(this.SizeInterval));
        CheckInterval(this.CollectionTimeout, nameof(this.CollectionTimeout));
        if (this.CpuCapacityCores is { } capacity && (!double.IsFinite(capacity) || capacity <= 0))
            throw new ArgumentOutOfRangeException(nameof(this.CpuCapacityCores));
        if (this.DisplayName is not null && !DatabaseMetricsDescriptor.IsLabel(this.DisplayName))
            throw new ArgumentException("Use a public label of 1 to 64 letters, numbers, spaces, hyphens or underscores.", nameof(this.DisplayName));
        return this with
        {
            DatabaseIdentity = CheckIdentity(this.DatabaseIdentity, nameof(this.DatabaseIdentity)),
            InstanceIdentity = CheckIdentity(this.InstanceIdentity, nameof(this.InstanceIdentity)),
            DisplayName = this.DisplayName?.Trim()
        };
    }

    private static void CheckInterval(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero || value.TotalMilliseconds >= uint.MaxValue)
            throw new ArgumentOutOfRangeException(name);
    }

    private static string CheckIdentity(string value, string name)
    {
        var trimmed = value?.Trim();
        if (trimmed is { Length: 0 or > 128 }) throw new ArgumentException("Use an identifier of 1 to 128 characters.", name);
        return trimmed;
    }
}
