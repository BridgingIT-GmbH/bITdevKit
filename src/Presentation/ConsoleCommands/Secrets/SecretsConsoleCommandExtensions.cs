// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Registers the console commands for the selected Secrets provider.</summary>
/// <example><code>services.AddSecrets(s => s.WithInMemory().AddConsoleCommands());</code></example>
public static class SecretsConsoleCommandExtensions
{
    /// <summary>Adds the secrets group once. Management commands honor the host's write switch.</summary>
    /// <example><code>secrets.AddConsoleCommands(environment.IsDevelopment());</code></example>
    public static SecretsBuilder AddConsoleCommands(this SecretsBuilder builder, bool enabled = true)
    {
        ArgumentNullException.ThrowIfNull(builder);
        if (!enabled)
        {
            return builder;
        }

        Register<SecretsStatusConsoleCommand>();
        Register<SecretsHealthConsoleCommand>();
        Register<SecretsEncryptionConsoleCommand>();
        Register<SecretsGenerateKeyConsoleCommand>();
        Register<SecretsListConsoleCommand>();
        Register<SecretsVersionsConsoleCommand>();
        Register<SecretsInfoConsoleCommand>();
        Register<SecretsRefreshConsoleCommand>();
        Register<SecretsInvalidateConsoleCommand>();
        Register<SecretsSetConsoleCommand>();
        Register<SecretsEnableConsoleCommand>();
        Register<SecretsDisableConsoleCommand>();
        Register<SecretsDeleteConsoleCommand>();
        Register<SecretsRecoverConsoleCommand>();
        Register<SecretsRestoreConsoleCommand>();
        return builder;

        void Register<T>() where T : class, IConsoleCommand =>
            builder.Services.TryAddEnumerable(ServiceDescriptor.Transient<IConsoleCommand, T>());
    }
}
