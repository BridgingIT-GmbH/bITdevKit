// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

/// <summary>Checks certificate restrictions before admission, selection and continued use.</summary>
/// <example><code>builder.RequirePrivateKey().RequireTrustedChain();</code></example>
public static class CertificateValidator
{
    internal static CertificateValidity GetValidity(CertificateBuilder settings, CertificateDetails details, DateTimeOffset now)
    {
        if (details is null) { return CertificateValidity.Unknown; }

        if (now < details.NotBefore) { return CertificateValidity.NotYetValid; }

        var remaining = details.ExpiresAt - now;
        if (remaining <= TimeSpan.Zero) { return CertificateValidity.Expired; }

        if (remaining <= settings.critical) { return CertificateValidity.Critical; }

        return remaining <= settings.warning ? CertificateValidity.ExpiringSoon : CertificateValidity.Valid;
    }

    internal static CertificateDetails Describe(X509Certificate2 certificate)
    {
        using var key = certificate.GetRSAPublicKey()
            ?? (AsymmetricAlgorithm)certificate.GetECDsaPublicKey()
            ?? certificate.GetDSAPublicKey();
        var extensions = certificate.Extensions;
        return new(
            certificate.Subject, certificate.Issuer, certificate.SerialNumber, certificate.Thumbprint,
            extensions["2.5.29.17"]?.Format(false),
            certificate.NotBefore.ToUniversalTime(), certificate.NotAfter.ToUniversalTime(), certificate.HasPrivateKey,
            certificate.PublicKey.Oid.FriendlyName ?? certificate.PublicKey.Oid.Value,
            key?.KeySize ?? 0, certificate.SignatureAlgorithm.FriendlyName ?? certificate.SignatureAlgorithm.Value,
            extensions["2.5.29.15"]?.Format(false), extensions["2.5.29.37"]?.Format(false));
    }

    internal static string[] Validate(CertificateBuilder settings, X509Certificate2 certificate, DateTimeOffset now)
    {
        var failures = new List<string>();
        var historical = settings.purposes.Contains(CertificatePurpose.HistoricalDecryption);
        try
        {
            if (now < certificate.NotBefore.ToUniversalTime()) { failures.Add("NotYetValid"); }

            if (!historical && now >= certificate.NotAfter.ToUniversalTime()) { failures.Add("Expired"); }

            if (settings.privateKey && !certificate.HasPrivateKey) { failures.Add("PrivateKeyRequired"); }

            if (settings.subjects.Any(x => !string.Equals(x, certificate.Subject, StringComparison.OrdinalIgnoreCase))) { failures.Add("SubjectMismatch"); }

            if (settings.issuers.Any(x => !string.Equals(x, certificate.Issuer, StringComparison.OrdinalIgnoreCase))) { failures.Add("IssuerMismatch"); }

            if (settings.thumbprints.Any(x => !MatchesThumbprint(certificate, x))) { failures.Add("ThumbprintMismatch"); }

            if (settings.purposes.Contains(CertificatePurpose.CertificateAuthority)
                && certificate.Extensions.OfType<X509BasicConstraintsExtension>().FirstOrDefault()?.CertificateAuthority != true)
            {
                failures.Add("CertificateAuthorityRequired");
            }

            foreach (var usage in certificate.Extensions.OfType<X509KeyUsageExtension>())
            {
                var flags = usage.KeyUsages;
                if ((flags & settings.usage) != settings.usage) { failures.Add("KeyUsage"); }

                if (settings.purposes.Contains(CertificatePurpose.CertificateAuthority) && !flags.HasFlag(X509KeyUsageFlags.KeyCertSign))
                {
                    failures.Add("KeyCertSignRequired");
                }

                if (settings.purposes.Contains(CertificatePurpose.ServerAuthentication)
                    && (flags & (X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.KeyAgreement)) == 0)
                {
                    failures.Add("ServerKeyUsage");
                }

                if (settings.purposes.Any(x => x is CertificatePurpose.Encryption or CertificatePurpose.Decryption or CertificatePurpose.HistoricalDecryption)
                    && (flags & (X509KeyUsageFlags.KeyEncipherment | X509KeyUsageFlags.DataEncipherment)) == 0)
                {
                    failures.Add("EncryptionKeyUsage");
                }
            }

            foreach (var extension in certificate.Extensions.OfType<X509EnhancedKeyUsageExtension>())
            {
                var allowed = extension.EnhancedKeyUsages.Cast<Oid>().Select(oid => oid.Value).ToHashSet();
                if (!allowed.Contains("2.5.29.37.0") && !settings.ekus.IsSubsetOf(allowed)) { failures.Add("ExtendedKeyUsage"); }
            }

            if (settings.chain)
            {
                using var chain = new X509Chain();
                chain.ChainPolicy.VerificationTime = now.UtcDateTime;
                chain.ChainPolicy.RevocationMode = settings.revocation;
                chain.ChainPolicy.UrlRetrievalTimeout = settings.timeout;
                if (historical) { chain.ChainPolicy.VerificationFlags = X509VerificationFlags.IgnoreNotTimeValid; }

                foreach (var oid in settings.ekus) { chain.ChainPolicy.ApplicationPolicy.Add(new Oid(oid)); }

                if (!chain.Build(certificate))
                {
                    failures.Add("ChainValidation");
                    failures.AddRange(chain.ChainStatus.Select(status => status.Status.ToString()));
                }
            }

            for (var index = 0; index < settings.validators.Count; index++)
            {
                try
                {
                    if (settings.validators[index](certificate).IsSuccess) { continue; }
                }
                catch (Exception) { /* Custom rule messages can contain credentials. */ }

                failures.Add($"CustomRule{index + 1}");
            }
        }
        catch (Exception)
        {
            failures.Add("CertificateUnreadable");
        }

        return [.. failures.Distinct()];
    }

    // The store owns every input until a single winner is transferred to the caller.
    internal static CertificateCandidate SelectStoreCertificate(CertificateBuilder settings, IEnumerable<X509Certificate2> certificates, DateTimeOffset now)
    {
        var source = settings.source;
        var valid = new List<X509Certificate2>();
        var failures = new HashSet<string>();
        foreach (var certificate in certificates)
        {
            var match = source.Find switch
            {
                X509FindType.FindByThumbprint => MatchesThumbprint(certificate, source.Input),
                X509FindType.FindBySubjectDistinguishedName => certificate.Subject.Equals(source.Input, StringComparison.OrdinalIgnoreCase),
                X509FindType.FindBySubjectName => certificate.GetNameInfo(X509NameType.SimpleName, false).Contains(source.Input, StringComparison.OrdinalIgnoreCase),
                _ => false
            };
            if (!match) { continue; }

            var errors = Validate(settings, certificate, now);
            if (errors.Length == 0) { valid.Add(certificate); }
            else { failures.UnionWith(errors); }
        }

        if (valid.Count == 0)
        {
            return failures.Count == 0
                ? new(Error: "CertificateMissing")
                : new(Error: "CertificateValidationFailed", Failures: [.. failures.Order(StringComparer.Ordinal)]);
        }

        var newest = valid.Max(x => x.NotBefore.ToUniversalTime());
        var eligible = valid.Where(x => settings.unique || x.NotBefore.ToUniversalTime() == newest).ToArray();
        return eligible.Length == 1
            ? new(eligible[0], Describe(eligible[0]))
            : new(Error: "CertificateAmbiguous");
    }

    private static bool MatchesThumbprint(X509Certificate2 certificate, string value) =>
        string.Equals(certificate.Thumbprint, value?.Replace(" ", string.Empty), StringComparison.OrdinalIgnoreCase);
}

internal readonly record struct CertificateCandidate(
    X509Certificate2 Certificate = null, CertificateDetails Details = null, string Error = null, string[] Failures = null);
