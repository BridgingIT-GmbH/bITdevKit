// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Configures a native database namespace alongside shared encryption and retention settings.</summary>
/// <example><code>services.AddSecrets(s => s.WithLiteDb(db => db.WithEncryption()));</code></example>
public sealed class LiteDbSecretsBuilder(IConfiguration configuration = null) : ManagedSecretsBuilder<LiteDbSecretsBuilder>(configuration)
{
    /// <summary>Gets or sets the database name previously registered with AddLiteDbDatabase.</summary>
    /// <example><code>db.DatabaseName = "credentials";</code></example>
    public string DatabaseName { get; set; } = "default";

    /// <summary>Gets or sets the common prefix for the two dedicated collections.</summary>
    /// <example><code>db.CollectionPrefix = "credentials";</code></example>
    public string CollectionPrefix { get; set; } = "secrets";

    /// <summary>Gets or sets the maximum rows in a native page, including its cursor lookahead.</summary>
    /// <example><code>db.MaxMaterializedRows = 1000;</code></example>
    public int MaxMaterializedRows { get; set; } = 10000;
}

/// <summary>Selects native managed storage without changing the LiteDB prerelease guard.</summary>
/// <example><code>services.AddSecrets(s => s.WithLiteDb().AllowSecretOperations());</code></example>
public static class LiteDbSecretsBuilderExtensions
{
    /// <summary>Selects the registered database and optionally configures storage encryption and retention.</summary>
    /// <example><code>services.AddSecrets(s => s.WithLiteDb(db => db.WithVersionLimit(3)));</code></example>
    public static SecretsBuilder WithLiteDb(this SecretsBuilder builder, Action<LiteDbSecretsBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        return builder.WithLiteDb(builder.Configuration, configure);
    }

    /// <summary>Supplies the configuration used by the managed builder's WithEncryption method.</summary>
    /// <example><code>services.AddSecrets(s => s.WithLiteDb(configuration, db => db.WithEncryption()));</code></example>
    public static SecretsBuilder WithLiteDb(this SecretsBuilder builder, IConfiguration configuration, Action<LiteDbSecretsBuilder> configure = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        var settings = new LiteDbSecretsBuilder(configuration);
        configure?.Invoke(settings);
        ArgumentOutOfRangeException.ThrowIfLessThan(settings.MaxMaterializedRows, 2, nameof(settings.MaxMaterializedRows));
        var feature = builder.Services.RegisterLiteDbFeature("secrets", ["names", "versions"], options =>
        {
            options.DatabaseName = settings.DatabaseName;
            options.CollectionPrefix = settings.CollectionPrefix;
            options.MaxMaterializedRows = settings.MaxMaterializedRows;
        });
        var file = LiteDbDatabaseRegistry.GetOrAdd(builder.Services).Get(feature.DatabaseName).Connection.Filename;
        builder.Services.AddHostedService<InitializeSecrets>();
        return builder.WithManagedStore("LiteDb", sp =>
            new LiteDbSecretsProvider(new LiteDbFeatureDatabase(sp.GetRequiredService<IServiceScopeFactory>(), feature), file),
            settings.Options, $"{feature.DatabaseName}/{feature.CollectionPrefix}");
    }

    private sealed class InitializeSecrets(IServiceProvider services, ILogger<InitializeSecrets> logger) : IHostedService
    {
        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var store = services.GetService<ManagedSecretStore>();
            if (store?.Repository is not LiteDbSecretsProvider repository || store.Encryption.CheckReady().IsFailure)
            {
                return;
            }

            try
            {
                await repository.InitializeAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                logger.LogWarning("[Secrets] LiteDB schema initialization failed. The next store operation will retry.");
            }
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
