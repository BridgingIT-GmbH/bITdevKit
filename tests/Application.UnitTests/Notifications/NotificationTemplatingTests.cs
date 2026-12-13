namespace BridgingIT.DevKit.Application.UnitTests.Notifications;

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using BridgingIT.DevKit.Application.Notifications;
using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using Xunit;

/// <summary>Verifies optional templating through typed notification admission and delivery.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~NotificationTemplatingTests</code></example>
public sealed class NotificationTemplatingTests
{
    private static readonly JsonSerializerOptions JsonOptions = DefaultJsonSerializerOptions.Create();

    /// <summary>Verifies culture precedence, HTML selection, and preservation of the supplied envelope.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_TemplateRequest_StoresPreparedEmail</code></example>
    [Theory]
    [InlineData("fr-FR", "de-de", true, "de-DE")]
    [InlineData("fr-FR", null, false, "fr-FR")]
    [InlineData(null, null, false, "en-US")]
    public async Task QueueAsync_TemplateRequest_StoresPreparedEmail(
        string messageCulture, string cultureOverride, bool includeHtml, string expectedCulture)
    {
        using var host = CreateHost(email => email.WithTemplating<DummyEmailTemplateStrategy>());
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var source = EmailMessage.Create()
            .Id(Guid.NewGuid())
            .From("sender@example.com", "Reservations")
            .To("guest@example.com")
            .Cc("desk@example.com")
            .Bcc("archive@example.com")
            .ReplyTo("help@example.com")
            .Priority(EmailMessagePriority.High)
            .Header("X-Reservation", "R-1042")
            .Subject("Supplied subject")
            .TextBody("Supplied body")
            .HtmlBody("<p>Supplied HTML</p>")
            .AddAttachment("reservation.txt", [1, 2], "text/plain");
        if (includeHtml)
            source.AddInlineResource("logo@example.com", "logo.png", [3, 4], "image/png");
        var email = source.Build();
        email.Culture = messageCulture;
        var request = new EmailTemplateRequest<Reservation>("reservation-confirmation", new("R-1042"), cultureOverride, includeHtml);

        var receipt = await sut.QueueAsync(email, request);

        receipt.IsSuccess.ShouldBeTrue();
        receipt.Value.MessageId.ShouldBe(email.Id);
        var payload = await store.LoadPayloadAsync(email.Id, CancellationToken.None);
        var saved = JsonSerializer.Deserialize<EmailMessage>(payload.Data, JsonOptions);
        saved.Id.ShouldBe(email.Id);
        saved.Culture.ShouldBe(messageCulture);
        saved.From.Address.ShouldBe(email.From.Address);
        saved.ReplyTo.Address.ShouldBe(email.ReplyTo.Address);
        saved.To.ShouldBe(email.To);
        saved.CC.ShouldBe(email.CC);
        saved.BCC.ShouldBe(email.BCC);
        saved.Priority.ShouldBe(email.Priority);
        saved.Headers["X-Reservation"].ShouldBe("R-1042");
        saved.Subject.ShouldBe($"reservation-confirmation {expectedCulture} R-1042");
        saved.TextBody.ShouldBe($"Reservation R-1042 ({expectedCulture})");
        saved.HtmlBody.ShouldBe(includeHtml ? $"<p>Reservation R-1042 ({expectedCulture})</p>" : null);
        saved.Attachments.ShouldHaveSingleItem().FileName.ShouldBe("reservation.txt");
        payload.Parts[0].ShouldBe(new byte[] { 1, 2 });
        saved.InlineResources.Count.ShouldBe(includeHtml ? 1 : 0);
        if (includeHtml)
        {
            saved.InlineResources[0].ContentId.ShouldBe("logo@example.com");
            payload.Parts[1].ShouldBe(new byte[] { 3, 4 });
        }

        email.Subject.ShouldBe("Supplied subject");
        email.Attachments[0].Content.ShouldBe(new byte[] { 1, 2 });
        using var json = JsonDocument.Parse(payload.Data);
        json.RootElement.TryGetProperty("model", out _).ShouldBeFalse();
    }

    /// <summary>Verifies strategy registration precedence and reuse of supplied content for ordinary email.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_TemplatingSetup_SelectsConfiguredStrategy</code></example>
    [Theory]
    [InlineData("omitted", true, "Supplied subject")]
    [InlineData("default", false, "Supplied subject")]
    [InlineData("default", true, "Default subject")]
    [InlineData("explicit", true, "reservation-confirmation en-US R-1042")]
    public async Task QueueAsync_TemplatingSetup_SelectsConfiguredStrategy(
        string mode, bool registerDefault, string expectedSubject)
    {
        using var host = CreateHost(email =>
        {
            if (mode == "default") email.WithTemplating();
            if (mode == "explicit") email.WithTemplating<DummyEmailTemplateStrategy>();
        }, configureServices: services =>
        {
            if (registerDefault) services.AddScoped<IEmailTemplateContentStrategy, DefaultEmailTemplateStrategy>();
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var ordinary = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var email = CreateEmail();
        var direct = CreateEmail();

        (await sut.QueueAsync(email, CreateRequest())).IsSuccess.ShouldBeTrue();
        (await ordinary.QueueAsync(direct, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        (await ReadEmailAsync(store, email.Id)).Subject.ShouldBe(expectedSubject);
        (await ReadEmailAsync(store, direct.Id)).Subject.ShouldBe("Supplied subject");
    }

    /// <summary>Verifies that supplied fallback content keeps the existing email validation rules.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_NoTemplateStrategy_ValidatesSuppliedContent</code></example>
    [Fact]
    public async Task QueueAsync_NoTemplateStrategy_ValidatesSuppliedContent()
    {
        using var host = CreateHost();
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var htmlOnly = new EmailMessage { Id = Guid.NewGuid(), To = ["guest@example.com"], HtmlBody = "<p>Ready</p>" };
        var noBody = new EmailMessage { Id = Guid.NewGuid(), To = ["guest@example.com"] };

        (await sut.QueueAsync(htmlOnly, CreateRequest())).IsSuccess.ShouldBeTrue();
        var rejected = await sut.QueueAsync(noBody, CreateRequest());

        rejected.Errors.ShouldContain(error => error is ValidationError);
        (await store.FindAsync(noBody.Id, CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>Verifies supplied email can queue even when the configured renderer fails to initialize.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_SuppliedContent_DoesNotActivateRenderer</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueAsync_SuppliedContent_DoesNotActivateRenderer(bool explicitStrategy)
    {
        var activations = 0;
        using var host = CreateHost(email =>
        {
            if (explicitStrategy)
                email.WithTemplating<DummyEmailTemplateStrategy>();
            else
                email.WithTemplating();
        }, configureServices: services =>
        {
            if (explicitStrategy)
                services.AddScoped<DummyEmailTemplateStrategy>(_ => FailActivation());
            else
                services.AddScoped<IEmailTemplateContentStrategy>(_ => FailActivation());
        });
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var templated = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var suppliedEmail = CreateEmail();
        var templatedEmail = CreateEmail();

        var suppliedReceipt = await sut.QueueAsync(suppliedEmail, CancellationToken.None);

        suppliedReceipt.IsSuccess.ShouldBeTrue();
        activations.ShouldBe(0);
        (await ReadEmailAsync(store, suppliedEmail.Id)).Subject.ShouldBe(suppliedEmail.Subject);

        var templatedReceipt = await templated.QueueAsync(templatedEmail, CreateRequest());

        templatedReceipt.IsFailure.ShouldBeTrue();
        activations.ShouldBe(1);
        (await store.FindAsync(templatedEmail.Id, CancellationToken.None)).ShouldBeNull();

        DummyEmailTemplateStrategy FailActivation()
        {
            activations++;
            throw new InvalidOperationException("The renderer could not be initialized.");
        }
    }

    /// <summary>Verifies that missing rendered content returns a validation failure before commit.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_IncompleteRenderedContent_FailsBeforeCommit</code></example>
    [Theory]
    [InlineData(" ", "Text", "<p>HTML</p>", "subject")]
    [InlineData("Subject", null, "<p>HTML</p>", "plain-text")]
    [InlineData("Subject", "Text", " ", "HTML")]
    public async Task QueueAsync_IncompleteRenderedContent_FailsBeforeCommit(
        string subject, string text, string html, string missingField)
    {
        using var host = CreateHost(email => email.WithTemplating<DummyEmailTemplateStrategy>());
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var probe = scope.ServiceProvider.GetRequiredService<RenderProbe>();
        probe.Render = _ => Task.FromResult(Result<EmailTemplateContent>.Success(new(subject, text, html)));
        var email = CreateEmail();

        var result = await sut.QueueAsync(email, CreateRequest() with { IncludeHtml = true });

        result.Errors.ShouldContain(error => error is ValidationError && error.Message.Contains(missingField, StringComparison.Ordinal));
        (await store.FindAsync(email.Id, CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>Verifies that invalid culture, renderer errors, and cancellation leave the outbox empty.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_PreparationFails_DoesNotCommitOrFallBack</code></example>
    [Fact]
    public async Task QueueAsync_PreparationFails_DoesNotCommitOrFallBack()
    {
        using var host = CreateHost(email => email.WithTemplating<DummyEmailTemplateStrategy>());
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var probe = scope.ServiceProvider.GetRequiredService<RenderProbe>();
        var email = CreateEmail();
        var request = CreateRequest();

        var invalidCulture = await sut.QueueAsync(email, request with { CultureOverride = "!" });
        invalidCulture.Errors.ShouldContain(error => error is ValidationError);
        probe.Invocations.ShouldBe(0);

        probe.Render = _ => Task.FromResult(Result<EmailTemplateContent>.Failure(new NotificationError("Template unavailable.")));
        var unavailable = await sut.QueueAsync(email, request);
        unavailable.Errors.ShouldContain(error => error is NotificationError && error.Message == "Template unavailable.");

        using var cancellation = new CancellationTokenSource();
        probe.Render = _ =>
        {
            cancellation.Cancel();
            return Task.FromResult(Result<EmailTemplateContent>.Success(new("Subject", "Text")));
        };
        await Should.ThrowAsync<OperationCanceledException>(() => sut.QueueAsync(email, request, cancellation.Token));
        (await store.FindAsync(email.Id, CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>Verifies templated replay compares the exact model bytes and the concrete HTML flag.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_TemplatedReplay_UsesExactRequest</code></example>
    [Fact]
    public async Task QueueAsync_TemplatedReplay_UsesExactRequest()
    {
        using var host = CreateHost(email => email.WithTemplating<DummyEmailTemplateStrategy>());
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var ordinary = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var probe = scope.ServiceProvider.GetRequiredService<RenderProbe>();
        probe.Render = _ => Task.FromResult(Result<EmailTemplateContent>.Success(new("Subject", "Text", "<p>HTML</p>")));
        var email = CreateEmail();
        var request = new EmailTemplateRequest<Dictionary<string, int>>("reservation-confirmation", new() { ["b"] = 2, ["a"] = 1 });

        var receipt = await sut.QueueAsync(email, request);
        receipt.IsSuccess.ShouldBeTrue();
        (await sut.QueueAsync(email, request)).Value.ShouldBe(receipt.Value);
        (await sut.QueueAsync(email, request with { IncludeHtml = true })).Errors.ShouldContain(error => error is ConflictError);
        (await sut.QueueAsync(email, request with { Model = new() { ["a"] = 1, ["b"] = 2 } }))
            .Errors.ShouldContain(error => error is ConflictError);
        (await ordinary.QueueAsync(email, CancellationToken.None)).Errors.ShouldContain(error => error is ConflictError);
        probe.Invocations.ShouldBe(1);

        var direct = CreateEmail();
        direct.Headers = new() { ["X-B"] = "2", ["X-A"] = "1" };
        var directReceipt = await ordinary.QueueAsync(direct, CancellationToken.None);
        directReceipt.IsSuccess.ShouldBeTrue();
        direct.Headers = new() { ["X-A"] = "1", ["X-B"] = "2" };
        (await ordinary.QueueAsync(direct, CancellationToken.None)).Value.ShouldBe(directReceipt.Value);
    }

    /// <summary>Verifies that losing a derived model type fails admission before rendering.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_UnconfiguredDerivedModel_FailsBeforeRendering</code></example>
    [Fact]
    public async Task QueueAsync_UnconfiguredDerivedModel_FailsBeforeRendering()
    {
        using var host = CreateHost(email => email.WithTemplating<DummyEmailTemplateStrategy>());
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var probe = scope.ServiceProvider.GetRequiredService<RenderProbe>();
        probe.Render = _ => Task.FromResult(Result<EmailTemplateContent>.Success(new("Subject", "Body")));
        var email = CreateEmail();
        var request = new EmailTemplateRequest<Booking>("reservation-confirmation", new LoyaltyBooking("R-1042", "Gold"));

        var result = await sut.QueueAsync(email, request);

        result.Errors.ShouldContain(error => error is ValidationError && error.Message.Contains("runtime type", StringComparison.Ordinal));
        probe.Invocations.ShouldBe(0);
        (await store.FindAsync(email.Id, CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>Verifies configured polymorphism preserves the model type and fingerprints its derived fields.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_ConfiguredPolymorphicModel_PreservesDerivedFields</code></example>
    [Fact]
    public async Task QueueAsync_ConfiguredPolymorphicModel_PreservesDerivedFields()
    {
        using var host = CreateHost(email => email.WithTemplating<DummyEmailTemplateStrategy>());
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var probe = scope.ServiceProvider.GetRequiredService<RenderProbe>();
        probe.Render = _ => Task.FromResult(Result<EmailTemplateContent>.Success(new("Subject", "Body")));
        var email = CreateEmail();
        var model = new LoyaltyBooking("R-1042", "Gold");
        var request = new EmailTemplateRequest<PolymorphicBooking>("reservation-confirmation", model);

        var receipt = await sut.QueueAsync(email, request);
        var replay = await sut.QueueAsync(email, request);
        var conflict = await sut.QueueAsync(email, request with { Model = model with { Tier = "Silver" } });

        receipt.IsSuccess.ShouldBeTrue();
        replay.Value.ShouldBe(receipt.Value);
        conflict.Errors.ShouldContain(error => error is ConflictError);
        probe.Invocations.ShouldBe(1);
        probe.Model.ShouldBeOfType<LoyaltyBooking>().ShouldBe(model);
        probe.Model.ShouldNotBeSameAs(model);
    }

    /// <summary>Verifies templated replay and rendering use the same normalized culture inputs.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_EquivalentCultureSpellings_ReplaysNormalizedRequest</code></example>
    [Theory]
    [InlineData("en-us", null, "en-US")]
    [InlineData(null, "en-us", null)]
    [InlineData("fr-fr", "en-us", "fr-FR")]
    public async Task QueueAsync_EquivalentCultureSpellings_ReplaysNormalizedRequest(
        string messageCulture, string cultureOverride, string normalizedMessageCulture)
    {
        using var host = CreateHost(email => email.WithTemplating<CultureEmailTemplateStrategy>());
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var email = CreateEmail();
        email.Culture = messageCulture;
        var request = CreateRequest() with { CultureOverride = cultureOverride };
        var normalizedOverride = cultureOverride is null ? null : "en-US";

        var receipt = await sut.QueueAsync(email, request);

        receipt.IsSuccess.ShouldBeTrue();
        email.Culture.ShouldBe(messageCulture);
        var stored = await ReadEmailAsync(store, email.Id);
        stored.Culture.ShouldBe(normalizedMessageCulture);
        stored.Subject.ShouldBe($"en-US|{normalizedOverride}");

        email.Culture = normalizedMessageCulture;
        var replay = await sut.QueueAsync(email, request with { CultureOverride = normalizedOverride });
        var conflict = await sut.QueueAsync(email, request with { CultureOverride = "en-GB" });

        replay.IsSuccess.ShouldBeTrue();
        replay.Value.ShouldBe(receipt.Value);
        conflict.Errors.ShouldContain(error => error is ConflictError);
    }

    /// <summary>Verifies that protected replay skips rendering and the worker sends the stored email.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_EncryptedTemplatedReplay_DeliversStoredEmail</code></example>
    [Fact]
    public async Task QueueAsync_EncryptedTemplatedReplay_DeliversStoredEmail()
    {
        using var host = CreateHost(email => email.WithTemplating<DummyEmailTemplateStrategy>(), configure: notifications =>
            notifications.WithEncryption(true, "active", new Dictionary<string, byte[]> { ["active"] = EncryptionHelper.GenerateAesKey() }));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var probe = scope.ServiceProvider.GetRequiredService<RenderProbe>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var ordinary = scope.ServiceProvider.GetRequiredService<INotificationService<EmailMessage>>();
        var email = CreateEmail();
        var request = CreateRequest();

        var receipt = await sut.QueueAsync(email, request, ct);
        receipt.IsSuccess.ShouldBeTrue();
        (await store.FindAsync(email.Id, ct)).Fingerprint.ShouldStartWith("g1:");
        Encoding.UTF8.GetString((await store.LoadPayloadAsync(email.Id, ct)).Data).ShouldNotContain("R-1042");
        (await sut.QueueAsync(email, request, ct)).Value.ShouldBe(receipt.Value);
        probe.Invocations.ShouldBe(1);

        await host.StartAsync(ct);
        try
        {
            var status = await ordinary.GetStatusAsync(email.Id, ct);
            while (status.Value.State is NotificationDeliveryState.Pending or NotificationDeliveryState.Leased)
            {
                await Task.Delay(20, ct);
                status = await ordinary.GetStatusAsync(email.Id, ct);
            }

            status.IsSuccess.ShouldBeTrue();
            status.Value.State.ShouldBe(NotificationDeliveryState.Accepted);
            probe.Invocations.ShouldBe(1);
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
        }
    }

    /// <summary>Verifies that per-type resolver overrides and print-specific request fields share admission without crossing types.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueAsync_CustomResolvers_IsolatesEmailAndPrint</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QueueAsync_CustomResolvers_IsolatesEmailAndPrint(bool configureTemplateFirst)
    {
        using var host = CreateHost(email =>
        {
            if (configureTemplateFirst) email.WithTemplating<DummyEmailTemplateStrategy>();
            email.WithContentResolver<SuppliedEmailResolver>();
            if (!configureTemplateFirst) email.WithTemplating<DummyEmailTemplateStrategy>();
        }, configure: notifications => notifications
            .AddTransport<PrintMessage, PrintTransport>("print", configure: print => print.WithContentResolver<PrintResolver>())
            .AddTransport<DirectPrintMessage, DirectPrintTransport>("direct-print"));
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<NotificationService<PrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var templatedEmail = scope.ServiceProvider.GetRequiredService<ITemplatedEmailService>();
        var directPrint = scope.ServiceProvider.GetRequiredService<INotificationService<DirectPrintMessage>>();
        var email = CreateEmail();
        var print = new PrintMessage(Guid.NewGuid(), "Supplied document");
        var request = new PrintTemplateRequest("reservation-ticket", new("R-1042"), "A5");
        var direct = new DirectPrintMessage(Guid.NewGuid(), "Direct document");

        (await templatedEmail.QueueAsync(email, CreateRequest())).IsSuccess.ShouldBeTrue();
        (await sut.QueueTemplatedAsync(print, request)).IsSuccess.ShouldBeTrue();
        (await sut.QueueTemplatedAsync(print, request with { Paper = "A4" })).Errors.ShouldContain(error => error is ConflictError);
        (await directPrint.QueueAsync(direct, CancellationToken.None)).IsSuccess.ShouldBeTrue();

        (await ReadEmailAsync(store, email.Id)).Subject.ShouldBe("Supplied subject");
        scope.ServiceProvider.GetRequiredService<RenderProbe>().Invocations.ShouldBe(0);
        var payload = await store.LoadPayloadAsync(print.Id, CancellationToken.None);
        JsonSerializer.Deserialize<PrintMessage>(payload.Data, JsonOptions).Document.ShouldBe("A5:R-1042");
        (await store.FindAsync(print.Id, CancellationToken.None)).TypeKey.ShouldBe("print");
        (await store.FindAsync(direct.Id, CancellationToken.None)).TypeKey.ShouldBe("direct-print");
    }

    /// <summary>Verifies that a resolver rejection reaches the caller and prevents outbox admission.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueTemplatedAsync_UnsupportedPrintRequest_ReturnsResolverFailure</code></example>
    [Fact]
    public async Task QueueTemplatedAsync_UnsupportedPrintRequest_ReturnsResolverFailure()
    {
        using var host = CreateHost(configure: notifications => notifications
            .AddTransport<PrintMessage, PrintTransport>("print", configure: print => print.WithContentResolver<PrintResolver>()));
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<NotificationService<PrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var print = new PrintMessage(Guid.NewGuid(), "Supplied document");
        var request = new PrintTemplateRequest("reservation-ticket", new("R-1042"), "A3");

        var result = await sut.QueueTemplatedAsync(print, request);

        result.IsFailure.ShouldBeTrue();
        result.Errors.ShouldContain(error => error is ValidationError && error.Message == "The requested paper format is unsupported.");
        (await store.FindAsync(print.Id, CancellationToken.None)).ShouldBeNull();
    }

    /// <summary>Verifies a transport without a resolver rejects explicit templating and accepts supplied content.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueTemplatedAsync_NoResolver_RejectsTemplateRequest</code></example>
    [Fact]
    public async Task QueueTemplatedAsync_NoResolver_RejectsTemplateRequest()
    {
        using var host = CreateHost(configure: notifications => notifications
            .AddTransport<DirectPrintMessage, DirectPrintTransport>("direct-print"));
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<NotificationService<DirectPrintMessage>>();
        var store = scope.ServiceProvider.GetRequiredService<INotificationOutboxStore>();
        var print = new DirectPrintMessage(Guid.NewGuid(), "Supplied document");
        var request = new NotificationTemplateRequest<Reservation>("reservation-ticket", new("R-1042"));

        var result = await sut.QueueTemplatedAsync(print, request);

        result.Errors.ShouldContain(error => error is ValidationError && error.Message.Contains("content resolver", StringComparison.Ordinal));
        (await store.FindAsync(print.Id, CancellationToken.None)).ShouldBeNull();
        (await sut.QueueAsync(print)).IsSuccess.ShouldBeTrue();
    }

    /// <summary>Verifies identical JSON from a different concrete request type conflicts with an existing submission.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~QueueTemplatedAsync_DifferentRequestType_ReturnsConflict</code></example>
    [Fact]
    public async Task QueueTemplatedAsync_DifferentRequestType_ReturnsConflict()
    {
        using var host = CreateHost(configure: notifications => notifications
            .AddTransport<PrintMessage, PrintTransport>("print", configure: print => print.WithContentResolver<PrintResolver>()));
        await using var scope = host.Services.CreateAsyncScope();
        var sut = scope.ServiceProvider.GetRequiredService<NotificationService<PrintMessage>>();
        var print = new PrintMessage(Guid.NewGuid(), "Supplied document");
        var request = new PrintTemplateRequest("reservation-ticket", new("R-1042"), "A5");
        var other = new OtherPrintTemplateRequest(request.TemplateName, request.Model, request.Paper);

        var receipt = await sut.QueueTemplatedAsync(print, request);
        var replay = await sut.QueueTemplatedAsync(print, request);
        var conflict = await sut.QueueTemplatedAsync(print, other);

        JsonSerializer.Serialize(other, JsonOptions).ShouldBe(JsonSerializer.Serialize(request, JsonOptions));
        receipt.IsSuccess.ShouldBeTrue();
        replay.IsSuccess.ShouldBeTrue();
        replay.Value.ShouldBe(receipt.Value);
        conflict.Errors.ShouldContain(error => error is ConflictError);
    }

    private static EmailMessage CreateEmail() => new()
    {
        Id = Guid.NewGuid(),
        To = ["guest@example.com"],
        Subject = "Supplied subject",
        TextBody = "Supplied body"
    };

    private static EmailTemplateRequest<Reservation> CreateRequest() => new("reservation-confirmation", new("R-1042"));

    private static async Task<EmailMessage> ReadEmailAsync(INotificationOutboxStore store, Guid id)
    {
        var payload = await store.LoadPayloadAsync(id, CancellationToken.None);
        return JsonSerializer.Deserialize<EmailMessage>(payload.Data, JsonOptions);
    }

    private static IHost CreateHost(
        Action<SmtpNotificationBuilder> configureEmail = null, Action<NotificationsBuilder> configure = null,
        Action<IServiceCollection> configureServices = null)
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Services.AddSingleton<RenderProbe>();
        configureServices?.Invoke(builder.Services);
        builder.Services.AddNotifications(builder.Configuration, notifications =>
        {
            notifications.WithInMemoryOutbox(options => options.Interval = TimeSpan.FromMilliseconds(20))
                .AddEmail(email =>
                {
                    email.WithFakeSmtpClient().WithSmtpSettings(settings => settings.Sender("Reservations", "sender@example.com"));
                    configureEmail?.Invoke(email);
                });
            configure?.Invoke(notifications);
        });
        return builder.Build();
    }

    /// <summary>A reservation model submitted to the test strategies.</summary>
    /// <param name="Reference">The reference used in rendered content.</param>
    /// <example><code>var reservation = new Reservation("R-1042");</code></example>
    public sealed record Reservation(string Reference);

    /// <summary>A booking contract that does not configure derived model types.</summary>
    /// <param name="Reference">The booking reference.</param>
    /// <example><code>var booking = new Booking("R-1042");</code></example>
    public record Booking(string Reference);

    /// <summary>A booking contract that recognizes loyalty bookings during JSON serialization.</summary>
    /// <param name="Reference">The booking reference.</param>
    /// <example><code>PolymorphicBooking booking = new LoyaltyBooking("R-1042", "Gold");</code></example>
    [JsonDerivedType(typeof(LoyaltyBooking), "loyalty")]
    public record PolymorphicBooking(string Reference) : Booking(Reference);

    /// <summary>A booking that carries a loyalty tier in addition to its reference.</summary>
    /// <param name="Reference">The booking reference.</param>
    /// <param name="Tier">The loyalty tier available to the renderer.</param>
    /// <example><code>var booking = new LoyaltyBooking("R-1042", "Gold");</code></example>
    public sealed record LoyaltyBooking(string Reference, string Tier) : PolymorphicBooking(Reference);

    /// <summary>Counts renderer calls and allows a test to supply a rendering outcome.</summary>
    /// <example><code>var calls = probe.Invocations;</code></example>
    public sealed class RenderProbe
    {
        /// <summary>Gets the number of times the dummy strategy was invoked.</summary>
        /// <example><code>probe.Invocations.ShouldBe(1);</code></example>
        public int Invocations { get; set; }

        /// <summary>Gets or sets the model received by the most recent renderer invocation.</summary>
        /// <example><code>probe.Model.ShouldBeOfType&lt;LoyaltyBooking&gt;();</code></example>
        public object Model { get; set; }

        /// <summary>Supplies a rendering outcome for a test instead of the dummy's deterministic content.</summary>
        /// <example><code>probe.Render = _ => Task.FromResult(Result&lt;EmailTemplateContent&gt;.Success(new("Subject", "Text")));</code></example>
        public Func<CancellationToken, Task<Result<EmailTemplateContent>>> Render { get; set; }
    }

    /// <summary>Renders deterministic email content for the strategy and admission tests.</summary>
    /// <param name="probe">Tracks invocations and optional test outcomes.</param>
    /// <example><code>email.WithTemplating&lt;DummyEmailTemplateStrategy&gt;();</code></example>
    public sealed class DummyEmailTemplateStrategy(RenderProbe probe) : IEmailTemplateContentStrategy
    {
        /// <inheritdoc />
        /// <example><code>var content = await strategy.RenderAsync(request, "de-DE", cancellationToken);</code></example>
        public Task<Result<EmailTemplateContent>> RenderAsync<TModel>(
            EmailTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken)
        {
            probe.Invocations++;
            probe.Model = request.Model;
            if (probe.Render is { } render)
                return render(cancellationToken);
            if (request.TemplateName != "reservation-confirmation" || request.Model is not Reservation reservation)
                return Task.FromResult(Result<EmailTemplateContent>.Failure(new NotificationError("Template unavailable.")));

            culture ??= "en-US";
            var body = $"Reservation {reservation.Reference} ({culture})";
            return Task.FromResult(Result<EmailTemplateContent>.Success(
                new($"{request.TemplateName} {culture} {reservation.Reference}", body, request.IncludeHtml ? $"<p>{body}</p>" : null)));
        }
    }

    /// <summary>Represents a host's default registered email template strategy.</summary>
    /// <example><code>services.AddScoped&lt;IEmailTemplateContentStrategy, DefaultEmailTemplateStrategy&gt;();</code></example>
    public sealed class DefaultEmailTemplateStrategy : IEmailTemplateContentStrategy
    {
        /// <inheritdoc />
        /// <example><code>var content = await strategy.RenderAsync(request, null, cancellationToken);</code></example>
        public Task<Result<EmailTemplateContent>> RenderAsync<TModel>(
            EmailTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken) =>
            Task.FromResult(Result<EmailTemplateContent>.Success(new("Default subject", "Default body")));
    }

    /// <summary>Exposes both culture values observed by the renderer in the stored subject.</summary>
    /// <example><code>email.WithTemplating&lt;CultureEmailTemplateStrategy&gt;();</code></example>
    public sealed class CultureEmailTemplateStrategy : IEmailTemplateContentStrategy
    {
        /// <inheritdoc />
        /// <example><code>var result = await strategy.RenderAsync(request, "en-US", cancellationToken);</code></example>
        public Task<Result<EmailTemplateContent>> RenderAsync<TModel>(
            EmailTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken) =>
            Task.FromResult(Result<EmailTemplateContent>.Success(new($"{culture}|{request.CultureOverride}", "Body")));
    }

    /// <summary>Overrides email strategy selection to use supplied content.</summary>
    /// <param name="supplied">The strategy that returns the submitted email content.</param>
    /// <example><code>email.WithContentResolver&lt;SuppliedEmailResolver&gt;();</code></example>
    public sealed class SuppliedEmailResolver(DefaultEmailContentStrategy supplied)
        : INotificationContentStrategyResolver<EmailMessage>
    {
        /// <inheritdoc />
        /// <example><code>var selection = resolver.Resolve(email, request);</code></example>
        public Result<INotificationContentStrategy<EmailMessage>> Resolve<TModel>(
            EmailMessage message, NotificationTemplateRequest<TModel> request) =>
            Result<INotificationContentStrategy<EmailMessage>>.Success(supplied);
    }

    /// <summary>Represents a print message in the shared admission test.</summary>
    /// <param name="Id">The notification ID.</param>
    /// <param name="Document">The supplied or prepared document reference.</param>
    /// <example><code>var print = new PrintMessage(Guid.NewGuid(), "reservation.pdf");</code></example>
    public sealed record PrintMessage(Guid Id, string Document) : INotificationMessage;

    /// <summary>Represents a print message type without content preparation.</summary>
    /// <param name="Id">The notification ID.</param>
    /// <param name="Document">The supplied document reference.</param>
    /// <example><code>var print = new DirectPrintMessage(Guid.NewGuid(), "reservation.pdf");</code></example>
    public sealed record DirectPrintMessage(Guid Id, string Document) : INotificationMessage;

    /// <summary>Extends a template request with the paper format used for print.</summary>
    /// <param name="TemplateName">The logical print template name.</param>
    /// <param name="Model">The reservation to include in the document.</param>
    /// <param name="Paper">The requested paper format.</param>
    /// <example><code>var request = new PrintTemplateRequest("reservation-ticket", reservation, "A5");</code></example>
    public sealed record PrintTemplateRequest(string TemplateName, Reservation Model, string Paper)
        : NotificationTemplateRequest<Reservation>(TemplateName, Model);

    /// <summary>Supplies the same serialized fields as a supported print request under a different contract.</summary>
    /// <param name="TemplateName">The logical print template name.</param>
    /// <param name="Model">The reservation to include in the document.</param>
    /// <param name="Paper">The requested paper format.</param>
    /// <example><code>var request = new OtherPrintTemplateRequest("reservation-ticket", reservation, "A5");</code></example>
    public sealed record OtherPrintTemplateRequest(string TemplateName, Reservation Model, string Paper)
        : NotificationTemplateRequest<Reservation>(TemplateName, Model);

    /// <summary>Selects and executes the print preparation strategy for the test transport.</summary>
    /// <example><code>print.WithContentResolver&lt;PrintResolver&gt;();</code></example>
    public sealed class PrintResolver : INotificationContentStrategyResolver<PrintMessage>, INotificationContentStrategy<PrintMessage>
    {
        /// <inheritdoc />
        /// <example><code>var selection = resolver.Resolve(print, request);</code></example>
        public Result<INotificationContentStrategy<PrintMessage>> Resolve<TModel>(
            PrintMessage message, NotificationTemplateRequest<TModel> request) =>
            request is PrintTemplateRequest { Paper: "A4" or "A5" }
                ? Result<INotificationContentStrategy<PrintMessage>>.Success(this)
                : Result<INotificationContentStrategy<PrintMessage>>.Failure(
                    new ValidationError("The requested paper format is unsupported."));

        /// <inheritdoc />
        /// <example><code>var result = await resolver.PrepareAsync(print, request, null, cancellationToken);</code></example>
        public Task<Result<PrintMessage>> PrepareAsync<TModel>(
            PrintMessage message, NotificationTemplateRequest<TModel> request, string culture, CancellationToken cancellationToken) =>
            Task.FromResult(request is PrintTemplateRequest print
                ? Result<PrintMessage>.Success(message with { Document = $"{print.Paper}:{print.Model.Reference}" })
                : Result<PrintMessage>.Failure(new ValidationError("A print template is required.")));
    }

    /// <summary>Accepts a prepared print message in the test host.</summary>
    /// <example><code>notifications.AddTransport&lt;PrintMessage, PrintTransport&gt;("print");</code></example>
    public sealed class PrintTransport : INotificationTransport<PrintMessage>
    {
        /// <inheritdoc />
        /// <example><code>var outcome = await transport.SendAsync(print, context, cancellationToken);</code></example>
        public Task<NotificationDeliveryOutcome> SendAsync(
            PrintMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new NotificationDeliveryOutcome(NotificationTransportDisposition.Accepted));
    }

    /// <summary>Accepts a direct print message in the test host.</summary>
    /// <example><code>notifications.AddTransport&lt;DirectPrintMessage, DirectPrintTransport&gt;("direct-print");</code></example>
    public sealed class DirectPrintTransport : INotificationTransport<DirectPrintMessage>
    {
        /// <inheritdoc />
        /// <example><code>var outcome = await transport.SendAsync(print, context, cancellationToken);</code></example>
        public Task<NotificationDeliveryOutcome> SendAsync(
            DirectPrintMessage message, NotificationDeliveryContext context, CancellationToken cancellationToken) =>
            Task.FromResult(new NotificationDeliveryOutcome(NotificationTransportDisposition.Accepted));
    }
}
