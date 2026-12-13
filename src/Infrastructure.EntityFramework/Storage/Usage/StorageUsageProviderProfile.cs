// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Storage;

/// <summary>Contains shipped verification state; artifacts are never read in production.</summary>
/// <example><code>var verified = StorageUsageProviderProfile.SqlServer.ScopedSamplingVerified;</code></example>
public sealed record StorageUsageProviderProfile
{
    /// <summary>Reports catalog support and shipped sampling eligibility for the two qualified relational engines.</summary>
    /// <example><code>var capabilities = StorageUsageProviderProfile.CapabilitiesFor(databaseProvider);</code></example>
    public static Application.Storage.StorageUsageCapabilities CapabilitiesFor(string provider, Application.Storage.StorageUsageFeature feature = Application.Storage.StorageUsageFeature.Documents)
    {
        var profile = provider switch
        {
            "Microsoft.EntityFrameworkCore.SqlServer" => SqlServer,
            "Npgsql.EntityFrameworkCore.PostgreSQL" => Postgres,
            _ => null
        };
        return new() { SupportsItemCount = profile is not null, SupportsPhysicalSize = profile is not null, SupportsSampling = feature == Application.Storage.StorageUsageFeature.Files ? (provider == "Microsoft.EntityFrameworkCore.SqlServer" ? SqlServerFiles.ScopedSamplingVerified : provider == "Npgsql.EntityFrameworkCore.PostgreSQL" && PostgresFiles.ScopedSamplingVerified) : profile?.ScopedSamplingVerified ?? false };
    }

    /// <summary>Gets whether native scoped sampling passed the scale and contention gates.</summary>
    /// <example><code>var verified = profile.ScopedSamplingVerified;</code></example>
    public bool ScopedSamplingVerified { get; init; }

    /// <summary>Gets the server major version covered by the shipped sampling proof.</summary>
    /// <example><code>var major = profile.ServerMajorVersion;</code></example>
    public int ServerMajorVersion { get; init; } = 16;

    /// <summary>Requires both a passing scoped proof and a matching engine generation.</summary>
    /// <example><code>var allowed = profile.AllowsSampling(connection.ServerVersion);</code></example>
    public bool AllowsSampling(string serverVersion) => this.ScopedSamplingVerified && int.TryParse(serverVersion?.Split('.')[0], out var major) && major == this.ServerMajorVersion;

    /// <summary>Gets the independent File Storage SQL Server verification profile.</summary>
    /// <example><code>var verified = StorageUsageProviderProfile.SqlServerFiles.ScopedSamplingVerified;</code></example>
    public static StorageUsageProviderProfile SqlServerFiles { get; } = new() { ScopedSamplingVerified = true };

    /// <summary>Gets the independent File Storage PostgreSQL verification profile.</summary>
    /// <example><code>var verified = StorageUsageProviderProfile.PostgresFiles.ScopedSamplingVerified;</code></example>
    public static StorageUsageProviderProfile PostgresFiles { get; } = new() { ScopedSamplingVerified = true };

    /// <summary>Gets the SQL Server 2022 rowstore profile qualified through one million items per feature.</summary>
    /// <example><code>var profile = StorageUsageProviderProfile.SqlServer;</code></example>
    public static StorageUsageProviderProfile SqlServer { get; } = new() { ScopedSamplingVerified = true };

    /// <summary>Gets the PostgreSQL 16 ordinary-relation profile qualified through one million items per feature.</summary>
    /// <example><code>var profile = StorageUsageProviderProfile.Postgres;</code></example>
    public static StorageUsageProviderProfile Postgres { get; } = new() { ScopedSamplingVerified = true };
}
