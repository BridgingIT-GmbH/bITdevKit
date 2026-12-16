// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using Microsoft.Extensions.Time.Testing;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

/// <summary>Generates independent, short-lived test material without touching a machine certificate store.</summary>
/// <example><code>using var certificate = CertificateFixture.Create();</code></example>
public static class CertificateFixture
{
    internal static readonly DateTimeOffset Now = new(2031, 2, 1, 12, 0, 0, TimeSpan.Zero);

    internal static X509Certificate2 Create(DateTimeOffset? from = null, DateTimeOffset? to = null, string name = "partner", bool serverOnly = false)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        if (serverOnly)
        {
            request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
            request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyEncipherment, false));
        }

        return request.CreateSelfSigned(from ?? Now.AddDays(-40), to ?? Now.AddDays(60));
    }

    internal static string Code<T>(Result<T> result) => result.Errors.Single().ShouldBeOfType<IntegrationError>().Code;

    internal static async Task Eventually(Func<bool> ready)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        while (!ready()) { await Task.Delay(TimeSpan.FromMilliseconds(5), deadline.Token); }
    }

    internal static async Task<T> Signal<T>(Task<T> signal) => await signal.WaitAsync(TimeSpan.FromSeconds(8));

    internal static FakeTimeProvider Clock() => new(Now);
}
