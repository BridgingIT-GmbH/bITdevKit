// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Loads one candidate from a frozen registration without exposing raw source errors.</summary>
/// <example><code>builder.FromPemFile(certificatePath, keyPath).WithPasswordFromConfiguration("Tls:Password");</code></example>
public static class CertificateSources
{
    internal static IntegrationError Error(string code) =>
        code == "CircularDependency"
            ? LookupChain.Cycle()
            : new IntegrationError(code, $"Certificate operation failed ({code}).", "Certificates", "Resolve");

    internal static async Task<CertificateCandidate> LoadAsync(
        CertificateBuilder settings, IServiceProvider services, TimeProvider time, bool refresh, CancellationToken cancellationToken)
    {
        if (settings.error != null) { return new(Error: settings.error); }

        var source = settings.source;
        X509Certificate2 certificate = null;
        try
        {
            var resolved = await GetPasswordAsync(settings, services, refresh, cancellationToken).ConfigureAwait(false);
            if (resolved.IsFailure) { return new(Error: Code(resolved)); }

            var password = resolved.Value;
            switch (source.Kind)
            {
                case "Memory":
                    certificate = source.Certificate;
                    break;
                case "Store":
                    return LoadStore(settings, time);
                case "PemFile":
                    var pem = await File.ReadAllTextAsync(source.Input, cancellationToken).ConfigureAwait(false);
                    var key = source.KeyPath == null ? null : await File.ReadAllTextAsync(source.KeyPath, cancellationToken).ConfigureAwait(false);
                    certificate = ImportPem(pem, key, password);
                    break;
                case "File":
                    var data = await File.ReadAllBytesAsync(source.Input, cancellationToken).ConfigureAwait(false);
                    certificate = Import(data, password);
                    break;
                case "Configuration":
                    var raw = ReadConfiguration(settings, source.Input);
                    if (string.IsNullOrWhiteSpace(raw)) { return new(Error: "CertificateMissing"); }

                    certificate = ImportText(raw, password);
                    break;
                case "Secrets":
                    var secret = await SecretCertificateSource.LoadAsync(services, source.Input, refresh, cancellationToken).ConfigureAwait(false);
                    if (secret.IsFailure) { return new(Error: Code(secret)); }

                    var bytes = secret.Value.Reveal();
                    certificate = Import(bytes, password, !secret.Value.Info.IsBinary);
                    break;
                default:
                    Result<X509Certificate2> supplied;
                    if (source.Factory != null)
                    {
                        supplied = await source.Factory(services, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        var provider = source.Provider != null
                            ? services.GetService(source.Provider) as ICertificateSource
                            : services.GetKeyedService<ICertificateSource>(source.Kind);
                        if (provider == null) { return new(Error: "CertificateProviderMissing"); }

                        supplied = await provider.LoadAsync(settings.name, cancellationToken).ConfigureAwait(false);
                    }

                    certificate = supplied.Value;
                    if (supplied.IsFailure)
                    {
                        var code = Code(supplied);
                        return new(certificate, Error: code is "CircularDependency" or "CertificateMissing" or "SecretsNotReady" or "SecretUnavailable"
                            ? code : "CertificateLoadFailed");
                    }

                    break;
            }

            if (certificate is null) { return new(Error: "CertificateMissing"); }

            var failures = CertificateValidator.Validate(settings, certificate, time.GetUtcNow());
            return new(certificate, CertificateValidator.Describe(certificate), failures.Length > 0 ? "CertificateValidationFailed" : null, failures);
        }
        catch (Exception exception)
        {
            return new(certificate, Error: exception switch
            {
                FileNotFoundException or DirectoryNotFoundException => "CertificateMissing",
                CryptographicException { HResult: unchecked((int)0x80070056) } => "IncorrectPassword",
                _ => "CertificateLoadFailed"
            });
        }
    }

    private static CertificateCandidate LoadStore(CertificateBuilder settings, TimeProvider time)
    {
        using var store = new X509Store(settings.source.Store, settings.source.Location);
        store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly);
        var certificates = store.Certificates;
        CertificateCandidate result = default;
        try
        {
            result = CertificateValidator.SelectStoreCertificate(settings, certificates, time.GetUtcNow());
            return result;
        }
        finally
        {
            foreach (var certificate in certificates)
            {
                if (!ReferenceEquals(certificate, result.Certificate)) { certificate.Dispose(); }
            }
        }
    }

    private static string ReadConfiguration(CertificateBuilder settings, string key)
    {
        if (!settings.consumers.Contains("Secrets:Encryption") || settings.configuration is not IConfigurationRoot root)
        {
            return settings.configuration?[key];
        }

        // A later EF import must never replace a bootstrap certificate or its password during reload.
        foreach (var provider in root.Providers.Reverse())
        {
            if (provider is not ISecretsConfigurationProvider && provider.TryGet(key, out var value))
            {
                return value;
            }
        }

        return null;
    }

    private static async Task<Result<string>> GetPasswordAsync(
        CertificateBuilder settings, IServiceProvider services, bool refresh, CancellationToken cancellationToken)
    {
        var input = settings.password;
        if (!input.Configured) { return Result<string>.Success(null); }

        if (input.Secret != null)
        {
            return await SecretCertificateSource.ReadPasswordAsync(services, input.Secret, refresh, cancellationToken).ConfigureAwait(false);
        }

        var password = input.Key != null ? ReadConfiguration(settings, input.Key) : input.Literal;
        if (input.Resolver != null)
        {
            var result = await input.Resolver(services, cancellationToken).ConfigureAwait(false);
            if (result.IsFailure)
            {
                return Result<string>.Failure(Error(Code(result) == "CircularDependency" ? "CircularDependency" : "PasswordUnavailable"));
            }

            password = result.Value;
        }

        return password != null ? Result<string>.Success(password) : Result<string>.Failure(Error("PasswordMissing"));
    }

    private static string Code<T>(Result<T> result) => result.Errors.OfType<IntegrationError>().FirstOrDefault()?.Code;

    private static X509Certificate2 Import(byte[] data, string password, bool text = false)
    {
        try
        {
            if (text || data.AsSpan().IndexOf("-----BEGIN CERTIFICATE-----"u8) >= 0)
            {
                return ImportText(Encoding.UTF8.GetString(data), password);
            }

            return X509Certificate2.GetCertContentType(data) switch
            {
                X509ContentType.Pkcs12 => X509CertificateLoader.LoadPkcs12(data, password, X509KeyStorageFlags.EphemeralKeySet),
                X509ContentType.Cert => X509CertificateLoader.LoadCertificate(data),
                _ => throw new CryptographicException()
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }
    }

    private static X509Certificate2 ImportText(string data, string password) =>
        data.Contains("-----BEGIN CERTIFICATE-----", StringComparison.Ordinal)
            ? ImportPem(data, null, password)
            : Import(Convert.FromBase64String(data), password);

    private static X509Certificate2 ImportPem(string certificate, string key, string password)
    {
        if (key == null && !certificate.Contains("PRIVATE KEY-----", StringComparison.Ordinal))
        {
            return X509Certificate2.CreateFromPem(certificate);
        }

        key ??= certificate;
        return key.Contains("BEGIN ENCRYPTED PRIVATE KEY", StringComparison.Ordinal)
            ? X509Certificate2.CreateFromEncryptedPem(certificate, key, password)
            : X509Certificate2.CreateFromPem(certificate, key);
    }
}
