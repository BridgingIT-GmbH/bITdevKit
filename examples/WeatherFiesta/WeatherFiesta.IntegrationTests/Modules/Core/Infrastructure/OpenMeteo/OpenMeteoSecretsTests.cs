// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Infrastructure;

using BridgingIT.DevKit.Examples.WeatherFiesta.Infrastructure.OpenMeteo;
using Microsoft.AspNetCore.WebUtilities;

/// <summary>Exercises the host's SQL Secrets and typed HTTP client, replacing only the Open-Meteo transport.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~OpenMeteoSecretsTests</code></example>
[Trait("Category", "Integration")]
[Collection(WeatherFiestaTestCollection.Name)]
public sealed class OpenMeteoSecretsTests(WeatherFiestaApplicationFactory factory) : IAsyncLifetime
{
    private const string SecretName = "open-meteo-api-key";
    private readonly Dictionary<string, string> originalSettings = [];

    /// <inheritdoc />
    public Task InitializeAsync() => factory.ResetDatabaseAsync();

    /// <inheritdoc />
    public Task DisposeAsync()
    {
        foreach (var (key, value) in this.originalSettings)
        {
            Environment.SetEnvironmentVariable(key, value);
        }

        // The host with the recording transport has been disposed. Restore the shared fixture.
        ActiveEntityConfigurator.SetGlobalServiceProvider(factory.Services);
        Rule.Settings.Logger = new RuleLogger(factory.Services.GetRequiredService<ILogger<RuleLogger>>());
        return Task.CompletedTask;
    }

    /// <summary>Checks readiness, encrypted seeds, every Open-Meteo route and rotation on the same client.</summary>
    /// <example><code>await GetWeatherAsync_EncryptedSqlKey_SendsKeyOnEveryOpenMeteoRequest(false, "api_key");</code></example>
    [Theory]
    [InlineData(false, "api_key")]
    [InlineData(true, "apikey")]
    public async Task GetWeatherAsync_EncryptedSqlKey_SendsKeyOnEveryOpenMeteoRequest(bool customer, string parameter)
    {
        using var wire = new WeatherTransport();
        // Core binds its options before ConfigureAppConfiguration runs. This fixture runs serially.
        this.SetHostSetting("Secrets__AllowSecretOperations", "true");
        if (customer)
        {
            const string Section = "Modules__Core__OpenMeteo__";
            this.SetHostSetting(Section + "ApiKeyQueryParameterName", "apikey");
            this.SetHostSetting(Section + "ForecastBaseUrl", "https://customer-api.open-meteo.com/v1/forecast");
            this.SetHostSetting(Section + "GeocodingBaseUrl", "https://customer-geocoding-api.open-meteo.com/v1");
            this.SetHostSetting(Section + "LookupBaseUrl", "https://customer-geocoding-api.open-meteo.com/v1/get");
        }

        await using var host = factory.WithWebHostBuilder(builder =>
        {
            builder.ConfigureServices(services =>
                services.AddHttpClient("open-meteo").ConfigurePrimaryHttpMessageHandler(() => wire));
        });
        await using var scope = host.Services.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var sut = services.GetRequiredService<IOpenMeteoClient>();
        var db = services.GetRequiredService<CoreDbContext>();
        var writer = services.GetRequiredService<ISecretService>();
        var status = services.GetRequiredService<IHttpClientStatusProvider>();
        status.GetStatus("open-meteo").Value.SecretKeys.ShouldBe(new[] { SecretName });

        var pending = await Should.ThrowAsync<OutboundRequestException>(() => sut.GetWeatherAsync(52m, 13m, "auto", 1));
        pending.Code.ShouldBe("SecretsNotReady");
        wire.Requests.ShouldBeEmpty();

        // The application factory disables hosted services. Run the same seed task after this host's gate opens.
        services.GetRequiredService<IDatabaseReadyService>().SetReady(nameof(CoreDbContext));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await ActivatorUtilities.CreateInstance<SecretsSeedStartupTask<CoreDbContext>>(services).ExecuteAsync(timeout.Token);
        var name = await db.SecretNames.SingleAsync(x => x.Name == SecretName);
        var version = await db.SecretVersions.SingleAsync(x => x.SecretId == name.SecretId);
        version.Encrypted.ShouldBeTrue();
        version.IsSecret.ShouldBeTrue();
        version.EncryptionKeyId.ShouldBe("demo");
        System.Text.Encoding.UTF8.GetString(version.Payload).ShouldNotContain("weatherfiesta-demo");
        (await db.SecretEncryptionKeys.AnyAsync()).ShouldBeFalse();

        (await sut.SearchCitiesAsync("Berlin", "DE")).Name.ShouldBe("Berlin");
        (await sut.LookupCityAsync(2950159)).Name.ShouldBe("Berlin");
        (await sut.GetWeatherAsync(52m, 13m, "Europe/Berlin", 2)).Current.Temperature.ShouldBe(18m);
        wire.Requests.Select(r => r.AbsolutePath).ShouldBe(new[] { "/v1/search", "/v1/get", "/v1/forecast" });
        wire.Requests.ShouldAllBe(r => r.Host.StartsWith("customer-", StringComparison.Ordinal) == customer);
        wire.Requests.ShouldAllBe(r => QueryHelpers.ParseQuery(r.Query)[parameter].Single() == "weatherfiesta-demo");
        QueryHelpers.ParseQuery(wire.Requests.Last().Query)["timezone"].Single().ShouldBe("Europe/Berlin");

        const string Replacement = "rotated+key&part=2";
        (await writer.SetAsync(SecretName, Replacement)).IsSuccess.ShouldBeTrue();
        (await sut.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        wire.Requests.Count.ShouldBe(5);
        wire.Requests.Skip(3).ShouldAllBe(r => QueryHelpers.ParseQuery(r.Query)[parameter].Single() == Replacement);

        (await writer.DisableAsync(SecretName)).IsSuccess.ShouldBeTrue();
        var disabled = await Should.ThrowAsync<OutboundRequestException>(() => sut.SearchCitiesAsync("Berlin"));
        disabled.Code.ShouldBe("SecretUnavailable");
        wire.Requests.Count.ShouldBe(5);
    }

    private void SetHostSetting(string key, string value)
    {
        this.originalSettings.Add(key, Environment.GetEnvironmentVariable(key));
        Environment.SetEnvironmentVariable(key, value);
    }

    private sealed class WeatherTransport : HttpMessageHandler
    {
        /// <summary>Gets the destinations observed at dispatch, before credential cleanup.</summary>
        /// <example><code>var uri = wire.Requests.Single();</code></example>
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            this.Requests.Add(request.RequestUri);
            request.Headers.Contains("X-Api-Key").ShouldBeFalse();
            var json = request.RequestUri.AbsolutePath switch
            {
                "/v1/search" => """{"results":[{"name":"Berlin","country_code":"DE"}]}""",
                "/v1/get" => """{"name":"Berlin","country_code":"DE"}""",
                "/v1/forecast" => """{"current":{"temperature_2m":18}}""",
                _ => throw new InvalidOperationException("Unexpected Open-Meteo endpoint.")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) });
        }
    }
}
