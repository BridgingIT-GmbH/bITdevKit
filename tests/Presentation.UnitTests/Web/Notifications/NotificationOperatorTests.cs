namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Notifications;

using System.Collections.Concurrent;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Presentation.Web.Notifications;
using BridgingIT.DevKit.Presentation.Web.Notifications.Dashboard;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Shouldly;
using Xunit;

/// <summary>Verifies authorization and outbox actions on the Notifications dashboard.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~NotificationOperatorTests</code></example>
public sealed class NotificationOperatorTests
{
    /// <summary>Verifies the global feature switch suppresses the API and dashboard routes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DisabledNotifications_DoNotMapOperatorRoutes</code></example>
    [Fact]
    public async Task DisabledNotifications_DoNotMapOperatorRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddDashboard(options => options.AllowAnonymous().WithGroupPath("/admin"));
        builder.Services.AddNotifications(builder.Configuration, notifications => notifications.Enabled(false).AddEndpoints("operators"));

        await using var app = builder.Build();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        using var dashboard = await sut.GetAsync("/admin/notifications");
        using var api = await sut.GetAsync("/_bdk/api/notifications");

        dashboard.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        api.StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>Verifies bounded batches and restoration when notifications share a timestamp.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~DashboardHistory_ContinuesAndRestoresWithinSelectedSize</code></example>
    [Fact]
    public async Task DashboardHistory_ContinuesAndRestoresWithinSelectedSize()
    {
        var clock = new FakeTimeProvider();
        var store = new InMemoryNotificationOutboxStore(clock);
        Guid[] ids =
        [
            new("00000000-0000-0000-0000-000000000001"),
            new("00000000-0000-0000-0000-000000000002"),
            new("00000000-0000-0000-0000-000000000003"),
            new("00000000-0000-0000-0000-000000000004")
        ];
        foreach (var id in ids.Take(3))
        {
            (await store.AdmitAsync(new() { Id = id, TypeKey = "email" }, new([1], []), CancellationToken.None)).IsSuccess.ShouldBeTrue();
        }

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, OperatorAuthentication>("test", _ => { });
        builder.Services.AddDashboard(options => options.WithGroupPath("/admin")
            .Authorize(authorization => authorization.UseExistingScheme("test").RequireRole("operator")));
        builder.Services.AddSingleton<INotificationOutboxStore>(store);
        builder.Services.AddScoped<NotificationOutboxQueries>();
        builder.Services.AddSingleton(new NotificationFeatureOptions(true));
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        sut.DefaultRequestHeaders.Add("X-Test-Role", "operator");
        const string pagePath = "/admin/notifications/data?type=email&take=2";

        var first = await sut.GetStringAsync(pagePath);
        ReadRows(first).ShouldBe([ids[2], ids[1]]);
        first.ShouldContain("2 rows loaded");
        var boundary = ReadAttribute(first, "data-boundary");
        var cursor = ReadAttribute(first, "data-next-cursor");
        cursor.ShouldNotBeNullOrWhiteSpace();
        boundary.ShouldNotBeNullOrWhiteSpace();

        (await store.AdmitAsync(new() { Id = ids[3], TypeKey = "email" }, new([1], []), CancellationToken.None)).IsSuccess.ShouldBeTrue();
        var restored = await sut.GetStringAsync($"{pagePath}&boundary={Uri.EscapeDataString(boundary)}");
        ReadRows(restored).ShouldBe([ids[2], ids[1]]);
        var older = await sut.GetStringAsync($"{pagePath}&boundary={Uri.EscapeDataString(boundary)}&cursor={Uri.EscapeDataString(cursor)}");
        ReadRows(older).ShouldBe([ids[0]]);
        older.ShouldContain("1 rows loaded");
        ReadAttribute(older, "data-next-cursor").ShouldBeEmpty();

        var empty = await sut.GetStringAsync("/admin/notifications/data?type=print");
        empty.ShouldContain("0 rows loaded");
        empty.ShouldContain("Rows per load");

        static Guid[] ReadRows(string html) => Regex.Matches(html, "data-dashboard-row-id=\"([^\"]+)\"")
            .Select(match => Guid.Parse(match.Groups[1].Value)).ToArray();

        static string ReadAttribute(string html, string name) =>
            WebUtility.HtmlDecode(Regex.Match(html, $"{name}=\"([^\"]*)\"").Groups[1].Value);
    }

    [Fact]
    public async Task OutboxRoutes_RequireConfiguredOperatorRole()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, OperatorAuthentication>("test", _ => { });
        builder.Services.AddAuthorizationBuilder().AddPolicy("operators", policy =>
            policy.RequireAuthenticatedUser().RequireRole("operator"));
        builder.Services.AddDashboard(options => options.WithGroupPath("/admin")
            .Authorize(authorization => authorization.UseExistingScheme("test").RequireRole("operator")));
        var store = Substitute.For<INotificationOutboxStore>();
        store.HistoryReadLimit.Returns(200);
        builder.Services.AddSingleton(store);
        builder.Services.AddScoped<NotificationOutboxQueries>();
        builder.Services.AddScoped<NotificationOutboxOperations>();
        builder.Services.AddSingleton(new NotificationFeatureOptions(true));
        new NotificationsBuilder(builder.Services, builder.Configuration).AddEndpoints("operators");
        var id = Guid.NewGuid();
        var row = new NotificationOutboxRecord
        {
            Id = id, TypeKey = "email", State = NotificationDeliveryState.PartiallyAccepted,
            QueuedAt = DateTimeOffset.UtcNow, Summary = "Reservation reminder",
            AcceptedRecipients = 1, RejectedRecipients = 2
        };
        store.SearchAsync(Arg.Any<NotificationOutboxQuery>(), Arg.Any<CancellationToken>()).Returns([row]);
        store.FindAsync(id, Arg.Any<CancellationToken>()).Returns(row);
        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        var paths = new[] { "/admin/notifications", "/admin/notifications/data",
            $"/admin/notifications/{id}", $"/_bdk/api/notifications/{id}", "/_bdk/api/notifications" };
        foreach (var path in paths)
        {
            using var response = await sut.GetAsync(path);
            response.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        }

        sut.DefaultRequestHeaders.Add("X-Test-Role", "reader");
        using var denied = await sut.GetAsync(paths[0]);
        denied.StatusCode.ShouldBe(HttpStatusCode.Redirect);
        denied.Headers.Location?.OriginalString.ShouldStartWith("/admin/access-denied");
        using var forbidden = await sut.GetAsync(paths[3]);
        forbidden.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
        sut.DefaultRequestHeaders.Remove("X-Test-Role");
        sut.DefaultRequestHeaders.Add("X-Test-Role", "operator");
        foreach (var path in paths)
        {
            using var response = await sut.GetAsync(path);
            response.StatusCode.ShouldBe(HttpStatusCode.OK);
            var contents = await response.Content.ReadAsStringAsync();
            contents.ShouldContain("Reservation reminder");
            contents.ShouldNotContain("recipient@example.com");
        }

        using var conflict = await sut.PostAsync($"/_bdk/api/notifications/{id}/retry", null);
        conflict.StatusCode.ShouldBe(HttpStatusCode.Conflict);

        store.SearchAsync(Arg.Is<NotificationOutboxQuery>(query => query.TypeKey == "empty"),
            Arg.Any<CancellationToken>()).Returns(Array.Empty<NotificationOutboxRecord>());
        store.SearchAsync(Arg.Is<NotificationOutboxQuery>(query => query.TypeKey == "broken"),
            Arg.Any<CancellationToken>()).Returns(Task.FromException<IReadOnlyList<NotificationOutboxRecord>>(new IOException()));
        (await sut.GetStringAsync("/admin/notifications/data?type=empty")).ShouldContain("No notifications match these filters");
        (await sut.GetStringAsync("/admin/notifications/data?type=broken")).ShouldContain("data-dashboard-query-error");
        (await sut.GetStringAsync(paths[0])).ShouldNotContain("Send test notification");
        await store.DidNotReceive().LoadPayloadAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Verifies that authenticated operators can compose and queue email and custom test notifications.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~AliveRoute_QueuesRegisteredChannelsWithAntiforgery</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AliveRoute_QueuesRegisteredChannelsWithAntiforgery(bool customPrintForm)
    {
        var admissions = new ConcurrentDictionary<Guid, (NotificationOutboxRecord Record, NotificationPayload Payload)>();
        var store = Substitute.For<INotificationOutboxStore>();
        store.HistoryReadLimit.Returns(200);
        store.SearchAsync(Arg.Any<NotificationOutboxQuery>(), Arg.Any<CancellationToken>()).Returns([]);
        store.SelectDueAsync(Arg.Any<IReadOnlyCollection<string>>(), Arg.Any<int>(), Arg.Any<CancellationToken>()).Returns([]);
        store.SelectMaintenanceAsync(Arg.Any<NotificationMaintenanceKind>(), Arg.Any<DateTimeOffset>(), Arg.Any<int>(),
            Arg.Any<CancellationToken>(), Arg.Any<IReadOnlyCollection<string>>()).Returns([]);
        store.FindAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>()).Returns(call =>
            admissions.TryGetValue(call.Arg<Guid>(), out var queued) ? queued.Record : null);
        store.AdmitAsync(Arg.Any<NotificationOutboxRecord>(), Arg.Any<NotificationPayload>(), Arg.Any<CancellationToken>()).Returns(call =>
        {
            var record = call.Arg<NotificationOutboxRecord>();
            record.QueuedAt = DateTimeOffset.UtcNow;
            admissions.TryAdd(record.Id, (record, call.Arg<NotificationPayload>())).ShouldBeTrue();
            return Result<NotificationReceipt>.Success(new(record.Id, record.QueuedAt));
        });

        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, OperatorAuthentication>("test", _ => { });
        builder.Services.AddAuthorizationBuilder().AddPolicy("operators", policy =>
            policy.RequireAuthenticatedUser().RequireRole("operator"));
        builder.Services.AddDashboard(options => options.WithGroupPath("/admin")
            .Authorize(authorization => authorization.UseExistingScheme("test").RequireRole("operator")));
        if (customPrintForm)
            builder.Services.AddNotificationAlive<AlivePrintMessage>("Print", [new("printer", "Printer")],
                (id, fields) => Result<AlivePrintMessage>.Success(new(id, fields["printer"])));
        builder.Services.AddNotifications(builder.Configuration, options =>
        {
            options.Services.AddSingleton<INotificationOutboxStore>(store);
            options.AddEmail(email => email.WithFakeSmtpClient().WithSmtpSettings(settings => settings.Sender("Reservations", "sender@example.com")))
                .AddTransport<AlivePrintMessage, AlivePrintTransport>("print");
            if (customPrintForm)
                options.AddEndpoints("operators", enabled: false);
        });

        await using var app = builder.Build();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapEndpoints();
        await app.StartAsync();
        using var sut = app.GetTestClient();
        const string pagePath = "/admin/notifications";
        const string action = pagePath + "/alive";
        var id = Guid.NewGuid();
        var detailsPath = $"{pagePath}/{id:D}/details";
        using var anonymous = await sut.PostAsync(action, CreateAliveForm(id, "print"));
        anonymous.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        using var anonymousDetails = await sut.GetAsync(detailsPath);
        anonymousDetails.StatusCode.ShouldBe(HttpStatusCode.Unauthorized);
        sut.DefaultRequestHeaders.Add("X-Test-Role", "reader");
        using var unauthorized = await sut.PostAsync(action, CreateAliveForm(id, "print"));
        new[] { HttpStatusCode.Forbidden, HttpStatusCode.Redirect }.ShouldContain(unauthorized.StatusCode);
        using var unauthorizedDetails = await sut.GetAsync(detailsPath);
        new[] { HttpStatusCode.Forbidden, HttpStatusCode.Redirect }.ShouldContain(unauthorizedDetails.StatusCode);
        admissions.ShouldBeEmpty();

        sut.DefaultRequestHeaders.Remove("X-Test-Role");
        sut.DefaultRequestHeaders.Add("X-Test-Role", "operator");
        using var api = await sut.GetAsync("/_bdk/api/notifications");
        api.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        (await sut.GetStringAsync("/admin")).ShouldContain("href=\"/admin/notifications\"");
        using var page = await sut.GetAsync(pagePath);
        page.StatusCode.ShouldBe(HttpStatusCode.OK);
        var html = await page.Content.ReadAsStringAsync();
        html.ShouldContain("Send test notification");
        html.ShouldContain("action=\"/admin/notifications/alive\"");
        html.ShouldContain("value=\"email\"");
        html.ShouldContain("value=\"print\"");
        html.ShouldContain(customPrintForm ? "name=\"field.printer\"" : "name=\"field.payload\"");
        var token = WebUtility.HtmlDecode(Regex.Match(html, "name=\"__RequestVerificationToken\" value=\"([^\"]+)\"").Groups[1].Value);
        token.ShouldNotBeNullOrWhiteSpace();
        var cookie = page.Headers.GetValues("Set-Cookie").Single(value => value.StartsWith(".AspNetCore.Antiforgery.", StringComparison.Ordinal));
        sut.DefaultRequestHeaders.Add("Cookie", cookie.Split(';')[0]);

        using var missingToken = await sut.PostAsync(action, CreateAliveForm(id, "print", fields: new() { ["printer"] = "test-queue" }));
        missingToken.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var unavailable = await sut.PostAsync(action, CreateAliveForm(id, "unregistered", token));
        unavailable.StatusCode.ShouldBe(HttpStatusCode.NotFound);
        using var invalidPrint = await sut.PostAsync(action, CreateAliveForm(id, "print", token));
        invalidPrint.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        if (!customPrintForm)
        {
            using var invalidJson = await sut.PostAsync(action, CreateAliveForm(id, "print", token, new() { ["payload"] = "[]" }));
            invalidJson.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        }

        admissions.ShouldBeEmpty();

        var emailId = Guid.NewGuid();
        var emailFields = new Dictionary<string, string>
        {
            ["recipient"] = "guest@example.com", ["subject"] = "Test reservation", ["message"] = "Your test message."
        };
        using var email = await sut.PostAsync(action, CreateAliveForm(emailId, "email", token, emailFields));
        email.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        email.Headers.Location?.OriginalString.ShouldBe($"{pagePath}/{emailId:D}");
        using var retry = await sut.PostAsync(action, CreateAliveForm(emailId, "email", token, emailFields));
        retry.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        var printFields = customPrintForm
            ? new Dictionary<string, string> { ["printer"] = "test-queue" }
            : new Dictionary<string, string> { ["payload"] = """{"printer":"test-queue","MESSAGEID":"ignored"}""" };
        using var print = await sut.PostAsync(action, CreateAliveForm(id, "print", token, printFields));
        print.StatusCode.ShouldBe(HttpStatusCode.Accepted);
        using var status = await sut.GetAsync(print.Headers.Location);
        status.StatusCode.ShouldBe(HttpStatusCode.OK);
        status.Content.Headers.ContentType?.MediaType.ShouldBe("application/json");

        store.SearchAsync(Arg.Is<NotificationOutboxQuery>(query => query.TypeKey == "print"), Arg.Any<CancellationToken>())
            .Returns([admissions[id].Record]);
        var fragment = await sut.GetStringAsync($"{pagePath}/data?type=print");
        fragment.ShouldContain($"href=\"{detailsPath}\"");
        fragment.ShouldContain("aria-haspopup=\"dialog\"");

        using var details = await sut.GetAsync(detailsPath);
        details.StatusCode.ShouldBe(HttpStatusCode.OK);
        details.Content.Headers.ContentType?.MediaType.ShouldBe("text/html");
        var delivery = await details.Content.ReadAsStringAsync();
        delivery.ShouldContain(id.ToString("D"));
        delivery.ShouldContain("<td>Pending</td>");
        delivery.ShouldNotContain("test-queue");
        using var missingDetails = await sut.GetAsync($"{pagePath}/{Guid.NewGuid():D}/details");
        missingDetails.StatusCode.ShouldBe(HttpStatusCode.NotFound);

        admissions.Count.ShouldBe(2);
        var jsonOptions = BridgingIT.DevKit.Common.DefaultJsonSerializerOptions.Create();
        admissions[emailId].Record.TypeKey.ShouldBe("email");
        var queuedEmail = JsonSerializer.Deserialize<EmailMessage>(admissions[emailId].Payload.Data, jsonOptions);
        queuedEmail.To.ShouldBe([emailFields["recipient"]]);
        queuedEmail.Subject.ShouldBe(emailFields["subject"]);
        queuedEmail.TextBody.ShouldBe(emailFields["message"]);
        admissions[id].Record.TypeKey.ShouldBe("print");
        var queuedPrint = JsonSerializer.Deserialize<AlivePrintMessage>(admissions[id].Payload.Data, jsonOptions);
        queuedPrint.Id.ShouldBe(id);
        queuedPrint.Printer.ShouldBe("test-queue");
    }

    private static FormUrlEncodedContent CreateAliveForm(Guid id, string type, string token = null, Dictionary<string, string> fields = null)
    {
        var values = new Dictionary<string, string> { ["submissionId"] = id.ToString("D"), ["type"] = type };
        if (token is not null) values.Add("__RequestVerificationToken", token);
        foreach (var (name, value) in fields ?? []) values.Add($"field.{name}", value);
        return new(values);
    }

    /// <summary>Represents a test print job addressed to a named queue.</summary>
    /// <example><code>var message = new AlivePrintMessage(id, "test-queue");</code></example>
    public sealed record AlivePrintMessage([property: JsonPropertyName("messageId")] Guid Id, string Printer) : INotificationMessage;

    /// <summary>Provides a local print transport for endpoint tests.</summary>
    /// <example><code>services.AddNotificationAlive&lt;AlivePrintMessage&gt;("Print", fields, compose);</code></example>
    public sealed class AlivePrintTransport : INotificationTransport<AlivePrintMessage>
    {
        /// <inheritdoc />
        /// <example><code>await transport.SendAsync(message, context, cancellationToken);</code></example>
        public Task<NotificationDeliveryOutcome> SendAsync(
            AlivePrintMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new NotificationDeliveryOutcome(NotificationTransportDisposition.Accepted));
    }

    public sealed class OperatorAuthentication(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (!this.Request.Headers.TryGetValue("X-Test-Role", out var role))
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new(ClaimTypes.Name, "tester"), new(ClaimTypes.Role, role)], this.Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new(identity), this.Scheme.Name)));
        }
    }
}
