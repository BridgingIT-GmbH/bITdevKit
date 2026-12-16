// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Reads certificate and password inputs from the selected Secrets provider.</summary>
/// <example><code>builder.FromSecret("pfx").WithPasswordFromSecret("password");</code></example>
public static class SecretCertificateSource
{
    internal static async Task<Result<SecretRecord>> LoadAsync(
        IServiceProvider services, string name, bool refresh, CancellationToken cancellationToken)
    {
        var provider = services.GetService<ISecretProvider>();
        if (provider is null) { return Result<SecretRecord>.Failure(CertificateSources.Error("SecretProviderMissing")); }

        var result = await provider.GetValueAsync(name, refresh, cancellationToken).ConfigureAwait(false);
        if (result.IsSuccess && result.Value != null) { return result; }

        var code = result.Errors.OfType<IntegrationError>().FirstOrDefault()?.Code switch
        {
            "SecretsNotReady" => "SecretsNotReady",
            "CircularDependency" => "CircularDependency",
            _ => "SecretUnavailable"
        };
        return Result<SecretRecord>.Failure(CertificateSources.Error(code));
    }

    internal static async Task<Result<string>> ReadPasswordAsync(
        IServiceProvider services, string name, bool refresh, CancellationToken cancellationToken)
    {
        var result = await LoadAsync(services, name, refresh, cancellationToken).ConfigureAwait(false);
        if (result.IsFailure) { return Result<string>.Failure().WithErrors(result.Errors); }

        if (result.Value.Info.IsBinary) { return Result<string>.Failure(CertificateSources.Error("PasswordTypeMismatch")); }

        var bytes = result.Value.Reveal();
        try { return Result<string>.Success(Encoding.UTF8.GetString(bytes)); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
