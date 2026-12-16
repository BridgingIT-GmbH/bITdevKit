// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using BridgingIT.DevKit.Presentation;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using static DashboardTests;

/// <summary>Checks public diagnostics with distinctive credential, payload and failure markers.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~DisclosureTests</code></example>
[Collection(ProcessWideStateTestCollection.Name)]
[Trait("IntegrationPhase", "11")]
public sealed class DisclosureTests
{
    private const string Secret = "synthetic-secret-85e9";
    private const string Binary = "synthetic-binary-b242";
    private const string Token = "synthetic-token-91a6";
    private const string Header = "synthetic-header-936a";
    private const string OAuth = "synthetic-oauth-2d15";
    private const string Body = "synthetic-chaos-a13d";
    private const string PrivateKey = "synthetic-private-key-18a2";
    private static readonly string[] Markers = [Secret, Binary, Token, Header, OAuth, Body, PrivateKey];

    /// <summary>Checks passive diagnostics and telemetry with a real RSA wrapper and caller-owned ciphertext.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Encryption_Observations</code></example>
    [Fact]
    [Trait("Feature", "SecretsEncryption")]
    public async Task Encryption_Observations_ExcludeMaterialAndPurpose()
    {
        var metrics = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, subscription) =>
        {
            if (instrument.Meter.Name == "bdk" && instrument.Name.StartsWith("bdk_secrets_"))
            {
                subscription.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            metrics.Enqueue(instrument.Name + JsonSerializer.Serialize(tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            metrics.Enqueue(instrument.Name + JsonSerializer.Serialize(tags.ToArray())));
        listener.Start();
        var audit = Substitute.For<ILogger<SecretTelemetry>>();
        using var rsa = RSA.Create(2048);
        using var certificate = new CertificateRequest("CN=shipping", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var repository = Substitute.For<IManagedSecretRepository, ISecretKeyRepository>();
        repository.CheckReady().Returns(Result.Success());
        repository.CheckHealthAsync(Arg.Any<CancellationToken>()).Returns(Result.Success());
        repository.ListAsync(Arg.Any<SecretQuery>(), Arg.Any<CancellationToken>()).Returns(Result<SecretPage>.Success(new([])));
        repository.GetEncryptionSummaryAsync(Arg.Any<CancellationToken>()).Returns(Result<SecretEncryptionSummary>.Success(new(true, 0, new Dictionary<string, long>())));
        var keys = (ISecretKeyRepository)repository;
        SecretKeyEnvelope wrapper = null;
        keys.ReadKeyAsync(Arg.Any<CancellationToken>()).Returns(_ => Task.FromResult(wrapper == null
            ? SecretFailure.Of<SecretKeyEnvelope>("SecretMissing") : Result<SecretKeyEnvelope>.Success(wrapper)));
        keys.TryCreateKeyAsync(Arg.Do<SecretKeyEnvelope>(key => wrapper = key), false, Arg.Any<CancellationToken>()).Returns(Result.Success());
        var options = new ManagedSecretsOptions();
        options.SelectCertificate("current", []);
        await using var app = await StartAsync(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddSingleton(audit);
            services.AddCertificates(c => c.Add("current", b => b.FromCertificate(certificate)));
            services.AddSecrets(s => s.WithManagedStore("Test", _ => repository, options, "store").AllowSecretOperations().WithDashboard());
        });
        using var client = Client(app);
        await app.Services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        await client.GetStringAsync("/ops/secrets/content");
        await keys.DidNotReceiveWithAnyArgs().ReadKeyAsync(default);
        await keys.DidNotReceiveWithAnyArgs().TryCreateKeyAsync(default, default, default);

        var sut = app.Services.GetRequiredService<ISecretEncryptionService>();
        var encrypted = await sut.EncryptAsync(Secret, PrivateKey);
        encrypted.IsSuccess.ShouldBeTrue();
        (await sut.DecryptAsync(encrypted.Value, PrivateKey)).Value.ShouldBe(Secret);
        var failure = await sut.DecryptAsync(encrypted.Value, Header);
        SecretFailure.Code(failure).ShouldBe("SecretEncryption");
        (await app.Services.GetRequiredService<ISecretService>().RewrapEncryptionKeyAsync()).IsSuccess.ShouldBeTrue();

        var report = await client.GetStringAsync("/ops/secrets/content") + Fields(audit) + JsonSerializer.Serialize(metrics)
            + JsonSerializer.Serialize(failure) + JsonSerializer.Serialize(app.Services.GetRequiredService<SecretStatusProvider>().GetStatus());
        foreach (var operation in new[] { "encrypt-string", "decrypt-string", "wrap", "unwrap", "rewrap" })
        {
            metrics.ShouldContain(item => item.Contains("bdk_secrets_duration") && item.Contains("\"" + operation + "\""));
        }

        var material = rsa.Decrypt(wrapper.WrappedKey, RSAEncryptionPadding.OaepSHA256);
        try
        {
            foreach (var marker in Markers.Append(encrypted.Value).Append(Convert.ToBase64String(wrapper.WrappedKey))
                .Append(Convert.ToBase64String(material, 0, 32)))
            {
                report.ShouldNotContain(marker);
            }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(material);
        }
    }

    /// <summary>Exercises middleware inputs, nested results, OAuth failure reporting, simulated HTTP responses and rendered dashboards.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Observations_Exclude</code></example>
    [Fact]
    public async Task Observations_ExcludeValuesAndErrors()
    {
        var measurements = new ConcurrentQueue<string>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, subscription) =>
        {
            if (instrument.Meter.Name == "bdk")
            {
                subscription.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((instrument, _, tags, _) =>
            measurements.Enqueue(instrument.Name + JsonSerializer.Serialize(tags.ToArray())));
        listener.SetMeasurementEventCallback<double>((instrument, _, tags, _) =>
            measurements.Enqueue(instrument.Name + JsonSerializer.Serialize(tags.ToArray())));
        listener.Start();
        var tokens = Substitute.For<ILogger<AccessTokenProvider>>();
        var record = new SecretRecord(new("material", IsBinary: true), Encoding.UTF8.GetBytes(Binary));
        await using var app = await StartAsync(services =>
        {
            services.AddSingleton<IMetricsService, MetricsService>();
            services.AddSingleton(tokens);
            services.AddSecrets(s => s.WithInMemory([record, SecretRecord.FromText("credential", Secret)]).WithDashboard());
            services.AddCertificates(c => c.Add("client", b => b.FromSecret("material").OnDemand().WithPassword(PrivateKey)))
                .WithHealthChecks().WithDashboard();
            services.AddAccessTokens(t => t
                .Add("ticket", b => b.FromToken(Token, DateTimeOffset.UtcNow.AddHours(1)))
                .Add("issuer", b => b.FromFactory((_, _) => throw new HttpRequestException($"{{\"error_description\":\"{OAuth}\"}}"))))
                .WithMetrics().WithHealthChecks().WithDashboard();
            services.AddHttpClient("orders").Configure(c => c.WithBaseAddress("https://orders.invalid")
                .WithHeader("X-Example", Header).WithMetrics().WithChaos(chaos => chaos.Enabled().InjectResponse(
                    1, HttpStatusCode.BadGateway, new Dictionary<string, string> { ["X-Example"] = Header }, Body)))
                .ConfigurePrimaryHttpMessageHandler(() => new UnexpectedRequest()).WithDashboard();
        });
        using var sut = Client(app);
        var services = app.Services;
        var provider = services.GetRequiredService<ISecretProvider>();
        var access = services.GetRequiredService<IAccessTokenProvider>();
        var text = await provider.GetAsync("credential");
        var bytes = await provider.GetBinaryAsync("material");
        var success = await access.GetAsync("ticket");
        text.Value.Reveal().ShouldBe(Secret);
        bytes.Value.Reveal().ShouldBe(Encoding.UTF8.GetBytes(Binary));
        success.Value.Reveal().ShouldBe(Token);
        var failed = await access.GetAsync("issuer");
        failed.IsFailure.ShouldBeTrue();
        var error = await Record.ExceptionAsync(() => access.GetRequiredAsync("issuer"));
        error.ShouldNotBeNull();
        var certificate = await services.GetRequiredService<ICertificateOperations>().LoadAsync("client");
        using var client = services.GetRequiredService<IHttpClientFactory>().CreateClient("orders");
        using var response = await client.GetAsync("/private?key=" + Secret);
        (await response.Content.ReadAsStringAsync()).ShouldBe(Body);
        var health = await services.GetRequiredService<HealthCheckService>().CheckHealthAsync();
        var observations = new
        {
            record, text, bytes, success, failed, certificate,
            Health = health.Entries.Select(item => new { item.Key, item.Value.Status, item.Value.Description, item.Value.Data, Error = item.Value.Exception?.ToString() }),
            Tokens = services.GetRequiredService<IAccessTokenStatusProvider>().GetAll(),
            Http = services.GetRequiredService<IHttpClientStatusProvider>().GetStatus()
        };
        measurements.ShouldContain(item => item.Contains("bdk_secrets_operations"));
        measurements.ShouldContain(item => item.Contains("bdk_access_tokens_requests"));
        var logs = Fields(tokens);
        logs.ShouldContain("issuer");
        await AssertRedactedAsync(sut, observations, JsonSerializer.Serialize(observations, new JsonSerializerOptions { IncludeFields = true }),
            JsonSerializer.Serialize(measurements), logs, error.ToString(), text.Value, bytes.Value, success.Value, failed.Errors);
    }

    /// <summary>Checks fresh classification, version conflicts and conditional writes across the complete HTTP boundary.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ExplicitActions</code></example>
    [Fact]
    public async Task ExplicitActions_RecheckVersionAndSensitivity()
    {
        const string displayText = "Public <em>text</em>";
        var audit = Substitute.For<ILogger<IntegrationOperationFilter>>();
        var runtime = Substitute.For<ILogger<SecretTelemetry>>();
        await using var app = await StartAsync(services =>
        {
            services.AddSingleton(audit);
            services.AddSingleton(runtime);
            services.AddSecrets(s => s.AllowSecretOperations().WithInMemory([
                SecretRecord.FromText("label", displayText, false),
                SecretRecord.FromText("credential", Secret),
                new SecretRecord(new("material", IsBinary: true, IsSecret: false), Encoding.UTF8.GetBytes(Binary))
            ]).WithDashboard(d => d.WithManagementPolicy("Manage")));
            services.AddAccessTokens().WithDashboard();
        });
        using var sut = Client(app, "manager");
        var service = app.Services.GetRequiredService<ISecretService>();
        var label = (await service.GetInfoAsync("label")).Value;
        var token = await TokenAsync(sut, "/ops/secrets?name=label");
        var labelView = await sut.GetStringAsync("/ops/secrets?name=label");
        labelView.ShouldNotContain("Public &lt;em");
        labelView.ShouldContain("View non-secret text");
        using var display = await PostAsync(sut, "/ops/secrets/display", token, ("name", "label"), ("version", label.Version));
        display.EnsureSuccessStatusCode();
        display.Headers.CacheControl.NoStore.ShouldBeTrue();
        display.Content.Headers.ContentType.MediaType.ShouldBe("text/plain");
        (await display.Content.ReadAsStringAsync()).ShouldBe(displayText);

        foreach (var name in new[] { "material", "credential" })
        {
            var info = (await service.GetInfoAsync(name)).Value;
            (await sut.GetStringAsync("/ops/secrets?name=" + name)).ShouldNotContain("View non-secret text");
            (await PostAsync(sut, "/ops/secrets/display", token, ("name", name), ("version", info.Version))).StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        }

        (await PostAsync(sut, "/ops/secrets/replace", token, ("name", "label"), ("revision", label.Revision),
            ("value", Secret))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await PostAsync(sut, "/ops/secrets/create", token, ("name", "label"), ("value", Secret))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        var replaced = await PostAsync(sut, "/ops/secrets/replace", token, ("name", "label"), ("revision", label.Revision),
            ("value", Secret), ("confirm", "true"));
        replaced.EnsureSuccessStatusCode();
        (await service.GetInfoAsync("label")).Value.IsSecret.ShouldBeTrue();
        var stale = await PostAsync(sut, "/ops/secrets/display", token, ("name", "label"), ("version", label.Version));
        stale.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        (await PostAsync(sut, "/ops/secrets/replace", token, ("name", "label"), ("revision", label.Revision), ("value", Secret),
            ("confirm", "true"))).StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await PostAsync(sut, "/ops/secrets/purge", token, ("name", "credential"))).StatusCode.ShouldBe(HttpStatusCode.NotFound);

        var fields = Fields(audit);
        fields.ShouldContain("display");
        fields.ShouldContain("Succeeded");
        fields.ShouldContain("Rejected");
        fields.ShouldContain("CorrelationId");
        fields.ShouldNotContain(displayText);
        await AssertRedactedAsync(sut, fields, Fields(runtime), await stale.Content.ReadAsStringAsync(), await replaced.Content.ReadAsStringAsync());
    }

    /// <summary>Proves request profiling drops sensitive query arguments even before the endpoint is selected.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Profiling_Excludes</code></example>
    [Theory]
    [InlineData("/ops/secrets/replace")]
    [InlineData("/ops/integrations/access-tokens/acquire")]
    public async Task Profiling_ExcludesOperationsBeforeRouting(string path)
    {
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithInMemory().WithDashboard()));
        var context = new DefaultHttpContext { RequestServices = app.Services };
        var request = context.Request;
        request.Path = path;
        request.Method = "POST";
        request.QueryString = QueryString.Create("argument", Secret);
        request.Headers.Authorization = "Bearer " + Token;
        request.Body = new MemoryStream(Encoding.UTF8.GetBytes(PrivateKey));

        var sut = RequestProfilingMetadataCapture.Capture(request, new());

        sut.Path.ShouldBe(path);
        string.IsNullOrEmpty(sut.QueryString).ShouldBeTrue();
        request.Body.Position.ShouldBe(0);
        AssertRedacted(JsonSerializer.Serialize(sut));
        request.Path = "/ops/secrets-archive";
        RequestProfilingMetadataCapture.Capture(request, new()).QueryString.ShouldContain(Secret);
    }

    private static string Fields<T>(ILogger<T> logger) =>
        string.Join("\n", logger.ReceivedCalls().Where(call => call.GetMethodInfo().Name == "Log").Select(call =>
        {
            var arguments = call.GetArguments();
            var fields = arguments[2] as IEnumerable<KeyValuePair<string, object>>;
            return $"{arguments[2]} {JsonSerializer.Serialize(fields)} {arguments[3]}";
        }));

    private static async Task AssertRedactedAsync(HttpClient client, params object[] observations)
    {
        foreach (var item in observations)
        {
            AssertRedacted(item.ToString());
        }

        foreach (var path in new[] { "/ops/content", "/ops/integrations?name=client", "/ops/integrations/access-tokens?name=issuer",
            "/ops/integrations/http-clients?name=orders", "/ops/integrations/diagnostics", "/ops/integrations/diagnostics/data",
            "/ops/integrations/health", "/ops/secrets?name=credential", "/ops/secrets/content?name=material" })
        {
            var response = await client.GetAsync(path);
            response.EnsureSuccessStatusCode();
            AssertRedacted(WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync()));
        }
    }

    private static void AssertRedacted(string output)
    {
        foreach (var marker in Markers)
        {
            output.ShouldNotContain(marker);
            output.ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(marker)));
        }
    }

    private sealed class UnexpectedRequest : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("The simulated response should have completed the request.");
    }
}
