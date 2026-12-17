// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Examples.WeatherFiesta.IntegrationTests.Presentation;

using System.Text.RegularExpressions;
using BridgingIT.DevKit.Application.Auditing;
using BridgingIT.DevKit.Application.Notifications;

/// <summary>Verifies audit capture for the sample host's business and notification operations.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AuditingSampleTests</code></example>
[Collection(WeatherFiestaTestCollection.Name)]
public sealed class AuditingSampleTests(WeatherFiestaApplicationFactory factory, ITestOutputHelper output) : IAsyncLifetime
{
    private HttpClient client;

    /// <inheritdoc />
    public async Task InitializeAsync()
    {
        factory.SetOutput(output);
        await factory.ResetDatabaseAsync();
        this.client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
    }

    /// <inheritdoc />
    public Task DisposeAsync()
    {
        this.client.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>Checks the audit records for city creation and reuse.</summary>
    /// <example><code>await tests.CreateCity_RecordsReuseDecisionAndActiveEntityMutationsWithoutChangeHistory();</code></example>
    [Fact]
    public async Task CreateCity_RecordsReuseDecisionAndActiveEntityMutationsWithoutChangeHistory()
    {
        factory.GeocodingClient.SearchCityAsync("Audit city", "NL", Arg.Any<CancellationToken>()).Returns(new GeocodingResultModel
        {
            Name = "Audit city", Country = "Netherlands", CountryCode = "NL", Latitude = 52, Longitude = 4,
            TimeZone = "Europe/Amsterdam", ExternalId = 99887766
        });
        using var response = await this.client.PostAsJsonAsync("/api/core/cities", new CityCreateModel { Name = "Audit city", CountryCode = "NL" });
        response.StatusCode.ShouldBe(HttpStatusCode.Created, await response.Content.ReadAsStringAsync());
        var model = await response.Content.ReadFromJsonAsync<CityModel>();
        var id = Guid.Parse(response.Headers.GetValues("X-Audit-Id").Single());
        await using var reading = factory.Services.CreateAsyncScope();
        var found = await reading.ServiceProvider.GetRequiredService<IAuditQueryService>().FindAsync(id);
        found.IsSuccess.ShouldBeTrue();
        found.Value.Record.Outcome.ShouldBe(AuditOutcome.Succeeded);
        found.Value.Record.Actions.Any(action => action.Details.ContainsKey("city.reused")).ShouldBeTrue();
        found.Value.Record.Actions.Any(action => action.Feature == "ActiveEntity" && action.Resources.Any(resource => resource.Id == model.Id)).ShouldBeTrue();
        found.Value.Record.EntityChanges.ShouldBeEmpty();
        (await reading.ServiceProvider.GetRequiredService<CoreDbContext>().AuditRecords.AnyAsync(row => row.AuditId == id)).ShouldBeTrue();
    }

    [Fact]
    public async Task AuditingDashboard_RendersForAdministrator()
    {
        using var response = await this.client.GetAsync("/_bdk/dashboard/auditing");
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await response.Content.ReadAsStringAsync()).ShouldContain("Auditing");
    }

    /// <summary>Verifies the administrator's test email is queued, delivered, and recorded in a linked audit trail.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~SendTestEmail_FromDashboard_RecordsLinkedAdmissionAndDelivery</code></example>
    [Fact]
    public async Task SendTestEmail_FromDashboard_RecordsLinkedAdmissionAndDelivery()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var ct = timeout.Token;
        const string pagePath = "/_bdk/dashboard/notifications";
        const string correlation = "weatherfiesta-test-email";
        var messageId = Guid.NewGuid();

        var page = await this.client.GetStringAsync(pagePath, ct);
        page.ShouldContain("Send test notification");
        var token = WebUtility.HtmlDecode(Regex.Match(page, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        token.ShouldNotBeNullOrWhiteSpace();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{pagePath}/alive")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["type"] = "email",
                ["submissionId"] = messageId.ToString("D"),
                ["field.recipient"] = "operator@example.com",
                ["field.subject"] = "Test forecast",
                ["field.message"] = "The test forecast is ready.",
                ["__RequestVerificationToken"] = token
            })
        };
        request.Headers.Add(CorrelationId.HeaderName, correlation);
        using var response = await this.client.SendAsync(request, ct);
        response.StatusCode.ShouldBe(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync(ct));

        await using var scope = factory.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var queued = await sut.GetStatusAsync(messageId, ct);
        queued.IsSuccess.ShouldBeTrue();
        queued.Value.State.ShouldBe(NotificationDeliveryState.Pending);

        var worker = factory.Services.GetRequiredService<NotificationOutboxService>();
        await worker.StartAsync(ct);
        try
        {
            while ((await sut.GetStatusAsync(messageId, ct)).Value.State != NotificationDeliveryState.Accepted)
                await Task.Delay(TimeSpan.FromMilliseconds(50), ct);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        await factory.Services.GetRequiredService<AuditRuntime>().WaitForIdleAsync(ct);
        var db = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
        var records = await db.AuditRecords.AsNoTracking().Where(record => record.CorrelationId == correlation).ToListAsync(ct);
        var admission = records.Single(record => record.Key == "notifications.admit");
        var delivery = records.Single(record => record.Key == "notifications.deliver");
        delivery.CausationAuditId.ShouldBe(admission.AuditId);
        delivery.Outcome.ShouldBe(nameof(AuditOutcome.Succeeded));
        (await db.NotificationOutbox.AsNoTracking().SingleAsync(record => record.Id == messageId, ct))
            .CorrelationId.ShouldBe(correlation);
    }
}
