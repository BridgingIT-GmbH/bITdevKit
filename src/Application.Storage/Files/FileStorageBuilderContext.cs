// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Provides the shared builder context for file storage registration.
/// </summary>
/// <example><code>services.AddFileStorage().WithUsageCollection(usage => usage.Enabled(true));</code></example>
public class FileStorageBuilderContext(IServiceCollection services)
{
    /// <summary>Configures File Storage collection independently of ordinary file operations.</summary>
    /// <example><code>builder.WithUsageCollection(usage => usage.Interval(TimeSpan.FromMinutes(5)));</code></example>
    public FileStorageBuilderContext WithUsageCollection(Action<StorageUsageCollectionOptionsBuilder> configure)
    {
        ArgumentNullException.ThrowIfNull(configure);
        var options = this.Services.Last(value => value.ServiceType == typeof(FileStorageOptions)).ImplementationInstance as FileStorageOptions;
        configure(new(options.UsageCollection));
        _ = options.UsageCollection.Snapshot();
        return this;
    }

    /// <summary>
    /// Gets the service collection used by the file storage registration flow.
    /// </summary>
    public IServiceCollection Services { get; } = services ?? throw new ArgumentNullException(nameof(services));
}
