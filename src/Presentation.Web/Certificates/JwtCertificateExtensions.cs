// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.Extensions.DependencyInjection;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;

/// <summary>Connects a bearer scheme to a named signing certificate and its public verification keys.</summary>
/// <example><code>services.AddJwtBearerAuthentication(configuration).WithSigningCertificate("issuer");</code></example>
public static class JwtCertificateExtensions
{
    /// <summary>Uses the current named key for the selected scheme. A public-only certificate can verify tokens.</summary>
    /// <example><code>authentication.WithSigningCertificate("issuer").WithPreviousSigningKeys(TimeSpan.FromMinutes(30));</code></example>
    public static AuthenticationBuilder WithSigningCertificate(
        this AuthenticationBuilder builder, string name, string scheme = JwtBearerDefaults.AuthenticationScheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        builder.Services.AddSingleton(new CertificateRequirement(name, "JwtBearer:" + scheme, CertificatePurpose.SignatureValidation));
        builder.Services.AddKeyedSingleton<JwtCertificateSigner>(scheme, (sp, _) =>
        {
            var history = sp.GetServices<PreviousKeys>().Where(item => item.Scheme == scheme).ToArray();
            return new JwtCertificateSigner(sp, name,
                history.SingleOrDefault(item => item.Name is null)?.Duration ?? TimeSpan.Zero,
                history.Where(item => item.Name is not null).ToDictionary(item => item.Name, item => item.Cutoff, StringComparer.OrdinalIgnoreCase));
        });
        if (scheme == JwtBearerDefaults.AuthenticationScheme)
        {
            builder.Services.AddSingleton(sp => sp.GetRequiredKeyedService<JwtCertificateSigner>(scheme));
        }

        builder.Services.AddOptions<JwtBearerOptions>(scheme).Configure(options =>
        {
            var validation = options.TokenValidationParameters;
            validation.RequireSignedTokens = true;
            validation.ValidateIssuerSigningKey = true;
            validation.IssuerSigningKey = null;
            validation.IssuerSigningKeys = null;
            validation.TryAllIssuerSigningKeys = false;
            validation.IssuerSigningKeyResolver = null;

            // A local issuer may have no discovery endpoint. Keep the host's issuer, audience and lifetime rules.
            if (options.ConfigurationManager is null && options.Configuration is null && validation.ValidIssuer is not null)
            {
                options.Configuration = new() { Issuer = validation.ValidIssuer };
            }
        }).PostConfigure<IServiceProvider>((options, sp) =>
        {
            // The bearer middleware has now selected the host's discovery or static issuer configuration.
            sp.GetRequiredKeyedService<JwtCertificateSigner>(scheme).ConfigureVerification(options);
        });
        return builder;
    }

    /// <summary>Retains public keys for a fixed interval from replacement, bounded by expiry and revocation.</summary>
    /// <example><code>authentication.WithPreviousSigningKeys(TimeSpan.FromHours(1));</code></example>
    public static AuthenticationBuilder WithPreviousSigningKeys(
        this AuthenticationBuilder builder, TimeSpan duration, string scheme = JwtBearerDefaults.AuthenticationScheme)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        builder.Services.AddSingleton(new PreviousKeys(scheme, duration));
        return builder;
    }

    /// <summary>Allows a previous public certificate after restart only until its original absolute cutoff.</summary>
    /// <example><code>authentication.WithPreviousSigningKeys("issuer-2025", originalCutoffUtc);</code></example>
    public static AuthenticationBuilder WithPreviousSigningKeys(this AuthenticationBuilder builder,
        string name, DateTimeOffset cutoffUtc, string scheme = JwtBearerDefaults.AuthenticationScheme)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        builder.Services.AddSingleton(new CertificateRequirement(name, "JwtBearer:" + scheme, CertificatePurpose.SignatureValidation));
        builder.Services.AddSingleton(new PreviousKeys(scheme, default, name, cutoffUtc.ToUniversalTime()));
        return builder;
    }

    private sealed record PreviousKeys(string Scheme, TimeSpan Duration, string Name = null, DateTimeOffset Cutoff = default);
}
