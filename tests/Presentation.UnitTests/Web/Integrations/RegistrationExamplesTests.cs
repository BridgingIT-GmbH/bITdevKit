// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Compiles the documented standalone clients and the complete named shipping registration.</summary>
/// <example><code>dotnet test --filter IntegrationPhase=12</code></example>
[Trait("IntegrationPhase", "12")]
public sealed class RegistrationExamplesTests
{
    /// <summary>Compiles both SQL setups and checks that registration never needs the database or private key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AddSecrets_Protection</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Feature", "SecretsEncryption")]
    public void AddSecrets_Protection_RegistersSharedStringService(bool certificate)
    {
        using var configuration = new ConfigurationManager();
        var services = new ServiceCollection();
        configuration["Secrets:Encryption:ActiveKeyId"] = "primary";
        configuration["Secrets:Encryption:Keys:primary"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        if (certificate)
        {
            services.AddCertificates(certificates => certificates.Add("secrets-encryption", c => c.FromStore("secrets.example.org").RequirePrivateKey()));
            services.AddSecrets(secrets => secrets.WithEntityFramework<AppDbContext>(ef => ef.WithEncryptionCertificate("secrets-encryption")));
        }
        else
        {
            services.AddSecrets(secrets => secrets.WithEntityFramework<AppDbContext>(configuration, ef => ef.WithEncryption(true)));
        }

        using var host = services.BuildServiceProvider();
        var sut = host.GetRequiredService<SecretStatusProvider>().GetStatus();
        sut.EncryptionMode.ShouldBe(certificate ? "Certificate" : "Master key");
        host.GetServices<ISecretEncryptionService>().Count().ShouldBe(1);
        host.GetRequiredService<ISecretService>().AllowSecretOperations.ShouldBeFalse();
    }

    /// <summary>Verifies that each registration form keeps the documented defaults and that fluent settings preserve the endpoint.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BuildDocumentedHosts</code></example>
    [Fact]
    public void BuildDocumentedHosts()
    {
        var builder = Host.CreateApplicationBuilder();
        var services = builder.Services;
        var configuration = builder.Configuration;
        configuration["HttpClients:shipping:BaseAddress"] = "https://shipping.example.com/";
        configuration["HttpClients:shipping:HealthCheck:Endpoint"] = "/health";
        configuration["HttpClients:rates:BaseAddress"] = "https://rates.example.com/";
        configuration["Secrets:Seeds:0:Key"] = "shipping-password";
        configuration["Secrets:Seeds:0:Value"] = "sentinel";
        configuration["Secrets:Encryption:ActiveKeyId"] = "active";
        configuration["Secrets:Encryption:Keys:active"] = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        const string issuer = "https://identity.example.com";
        services.AddDbContext<AppDbContext>();
        services.AddSecrets(secrets => secrets
            .WithEntityFramework<AppDbContext>(configuration, ef => ef
                .WithEncryption()
                .WithSeeds()
                .WithConfigurationProvider())
            .AllowSecretOperations()
            .WithDashboard(d => d.WithManagementPolicy("ManageSecrets")));
        services.AddCertificates(certificates => certificates
            .Add("shipping-client", certificate => certificate
                .FromSecret("shipping-pfx")
                .WithPasswordFromSecret("shipping-password")))
            .WithDashboard(d => d.AllowOperations().WithOperationsPolicy("ManageIntegrations"));
        services.AddAccessTokens(tokens => tokens
            .Add("shipping-token", token => token
                .WithAuthority(issuer)
                .WithClientId("shipping-service")
                .WithClientAssertionCertificate("shipping-client")
                .WithScopes("shipping.read")))
            .WithDashboard();
        services.AddHttpClient("shipping")
            .Configure(configuration, client => client.WithAccessToken("shipping-token").WithMetrics().WithResilience())
            .WithDashboard();
        services.AddHttpClient("rates").Configure(configuration);
        services.AddHttpClient<ShippingClient>()
            .Configure(client => client.WithBaseAddress("https://shipping.example.com/").WithApiKey("development-only"));

        using var sut = builder.Build();
        var factory = sut.Services.GetRequiredService<IHttpClientFactory>();
        using var client = factory.CreateClient("shipping");
        using var rates = factory.CreateClient("rates");
        using var typed = sut.Services.GetRequiredService<ShippingClient>().Client;
        client.BaseAddress.ShouldBe(new Uri("https://shipping.example.com/"));
        typed.BaseAddress.ShouldBe(client.BaseAddress);
        rates.BaseAddress.ShouldBe(new Uri("https://rates.example.com/"));
        sut.Services.GetRequiredService<ISecretService>().AllowSecretOperations.ShouldBeTrue();
        var certificate = sut.Services.GetRequiredService<ICertificateStatusProvider>().GetStatus("shipping-client").Value;
        certificate.LoadTimeout.ShouldBe(TimeSpan.FromSeconds(30));
        certificate.WarnBeforeExpiration.ShouldBe(TimeSpan.FromDays(30));
        certificate.CriticalBeforeExpiration.ShouldBe(TimeSpan.FromDays(7));
        certificate.FailurePolicy.ShouldBe(CertificateFailurePolicy.Required);
        certificate.SecretName.ShouldBe("shipping-pfx");
        certificate.PasswordSecretName.ShouldBe("shipping-password");
        var token = sut.Services.GetRequiredService<IAccessTokenStatusProvider>().GetStatus("shipping-token").Value;
        token.CertificateName.ShouldBe(certificate.Name);
        token.AuthenticationMethod.ShouldBe("private_key_jwt");
        token.IsUsable.ShouldBeFalse();
        token.UsesHttp.ShouldBeFalse();
        token.History.ShouldBeEmpty();
        var http = sut.Services.GetRequiredService<IHttpClientStatusProvider>().GetStatus("shipping").Value;
        http.ConfigurationError.ShouldBeFalse();
        http.ResilienceEnabled.ShouldBeTrue();
        http.MetricsEnabled.ShouldBeTrue();
        http.ChaosEnabled.ShouldBeFalse();
        http.Traffic.Window.ShouldBe(TimeSpan.FromMinutes(15));
        var probe = sut.Services.GetRequiredService<IHttpClientHealthTransport>().GetOptions("shipping").Value;
        probe.Endpoint.ShouldBe("/health");
        probe.Timeout.ShouldBe(TimeSpan.FromSeconds(5));
        probe.Method.ShouldBe("GET");
        probe.Readiness.ShouldBe("DiagnosticsOnly");
        probe.Interval.ShouldBeNull();
        configuration.GetRedactedDebugView().ShouldNotContain("sentinel");
        foreach (var family in new[] { "certificates", "access_tokens", "httpclients", "secrets" })
        {
            MetricsFeatureNames.Resolve(Metrics.NormalizeName(family + ".operations")).ShouldBe(family);
        }
    }

    /// <summary>Models a typed partner client composed by the standard HTTP factory.</summary>
    /// <example><code>services.AddHttpClient&lt;ShippingClient&gt;();</code></example>
    public sealed record ShippingClient(HttpClient Client);
}
