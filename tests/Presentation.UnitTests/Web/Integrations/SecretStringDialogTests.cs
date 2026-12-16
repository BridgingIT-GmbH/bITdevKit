// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.Web.Integrations;

using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.RegularExpressions;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using static DashboardTests;

/// <summary>Exercises the manager-only encryption tools through the configured dashboard group.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SecretStringDialogTests</code></example>
[Trait("Feature", "SecretsEncryption")]
public sealed class SecretStringDialogTests
{
    private const string Page = "/ops/secrets";
    private const string Action = Page + "/encrypt-string";

    /// <summary>Checks that managers can generate development keys locally even before configuring encryption or enabling writes.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GenerateMasterKey_RequiresManagement</code></example>
    [Theory]
    [InlineData("secret-reader", "Manage", false)]
    [InlineData("manager", null, false)]
    [InlineData("manager", "Manage", true)]
    public async Task GenerateMasterKey_RequiresManagementWithoutProviderAccess(string role, string policy, bool allowed)
    {
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithInMemory()
            .WithDashboard(d => d.WithReadPolicy("ReadSecrets").WithManagementPolicy(policy))));
        using var sut = Client(app, role);

        var page = await sut.GetStringAsync(Page);
        var content = await sut.GetStringAsync(Page + "/content");

        page.Contains("id=\"secrets-tools\" class=\"dashboard-tools\"").ShouldBe(allowed);
        page.Contains("action=\"/ops/secrets/invalidate-all\"").ShouldBe(allowed);
        page.Contains("id=\"secret-generate-key-dialog\"").ShouldBe(allowed);
        page.Contains("data-dashboard-help data-bs-toggle=\"tooltip\"").ShouldBe(allowed);
        page.Contains("data-bs-target=\"#secret-generate-key-dialog\"").ShouldBe(allowed);
        content.Contains("data-secret-manager=\"true\"").ShouldBe(allowed);
        content.ShouldNotContain("data-bs-target=\"#secret-generate-key-dialog\"");
        content.ShouldNotContain("/invalidate-all");
        content.ShouldNotContain("id=\"secret-generate-key-dialog\"");
        page.ShouldNotContain("id=\"secret-encrypt-dialog\"");
        page.ShouldNotContain(Page + "/generate-key");
        app.Services.GetRequiredService<ISecretService>().AllowSecretOperations.ShouldBeFalse();
    }

    /// <summary>Groups provider tools in the persistent toolbar on both tabs while retaining cache confirmation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Tools_StayInToolbar</code></example>
    [Theory]
    [InlineData("")]
    [InlineData("/deleted")]
    public async Task Tools_StayInToolbarAcrossMetadataRefreshes(string tab)
    {
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithInMemory(m => m.WithEncryption())
            .WithDashboard(d => d.WithManagementPolicy("Manage"))));
        using var sut = Client(app, "manager");

        var page = await sut.GetStringAsync(Page + tab);
        var content = await sut.GetStringAsync(Page + tab + "/content");

        var toolbar = page[..page.IndexOf("aria-label=\"Secrets views\"", StringComparison.Ordinal)];
        var menu = Regex.Match(toolbar, "<details id=\"secrets-tools\".*?</details>", RegexOptions.Singleline).Value;
        menu.ShouldContain(">Tools</summary>");
        menu.ShouldContain("data-bs-target=\"#secret-encrypt-dialog\"");
        menu.ShouldContain("data-bs-target=\"#secret-generate-key-dialog\"");
        menu.ShouldContain("action=\"/ops/secrets/invalidate-all\"");
        menu.ShouldContain("data-confirm=\"Remove all locally cached values on this host?\"");
        menu.ShouldContain("name=\"__RequestVerificationToken\"");
        content.ShouldContain("data-can-encrypt=\"true\"");
        content.ShouldNotContain("id=\"secrets-tools\"");
        content.ShouldNotContain("data-bs-target=\"#secret-encrypt-dialog\"");
    }

    /// <summary>Verifies that application code can read the exact input and no named secret or sensitive audit field is created.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptString_UsesProvider</code></example>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EncryptString_UsesProviderWithoutNamedWritePermission(bool certificate)
    {
        const string Purpose = "shipping.orders.private-reference.721";
        const string Plaintext = "  demo+&=雪\nsecond line  ";
        using var rsa = RSA.Create(2048);
        using var wrapping = new CertificateRequest("CN=shipping", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1)
            .CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
        var audit = Substitute.For<ILogger<IntegrationOperationFilter>>();
        await using var app = await StartAsync(services =>
        {
            services.AddSingleton(audit);
            if (certificate)
            {
                services.AddCertificates(c => c.Add("wrapper", b => b.FromCertificate(wrapping)));
            }

            services.AddSecrets(s => s.WithInMemory(memory =>
            {
                if (certificate) { memory.WithEncryptionCertificate("wrapper"); }
                else { memory.WithEncryption(); }
            }).WithDashboard(d => d.WithReadPolicy("ReadSecrets").WithManagementPolicy("Manage")));
        });
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, Page);
        var html = await sut.GetStringAsync(Page);
        html.ShouldContain("id=\"secret-generate-key-dialog\"");
        html.ShouldContain("action=\"" + Action + "\"");
        html.ShouldContain("name=\"plaintext\"");
        html.ShouldContain("name=\"purpose\"");
        var dialog = html[html.IndexOf("id=\"secret-encrypt-dialog\"", StringComparison.Ordinal)..];
        Regex.Count(dialog, "<button[^>]*data-dashboard-help[^>]*aria-label=\"[^\"]+\"").ShouldBe(3);
        dialog.ShouldContain("aria-describedby=\"secret-purpose-help\"");
        dialog.ShouldContain("aria-describedby=\"secret-plaintext-help\"");
        var button = Regex.Match(html, "<button[^>]*data-bs-target=\"#secret-encrypt-dialog\"[^>]*>").Value;
        button.ShouldNotBeEmpty();
        button.ShouldNotContain("disabled");
        html.ShouldNotContain("/decrypt");
        var store = app.Services.GetRequiredService<ISecretService>();
        store.AllowSecretOperations.ShouldBeFalse();

        using var response = await PostAsync(sut, Action, token, ("purpose", Purpose), ("plaintext", Plaintext));

        response.EnsureSuccessStatusCode();
        response.Headers.CacheControl.NoStore.ShouldBeTrue();
        response.Content.Headers.ContentType.MediaType.ShouldBe("text/plain");
        response.Headers.GetValues("X-Content-Type-Options").Single().ShouldBe("nosniff");
        var encrypted = await response.Content.ReadAsStringAsync();
        encrypted.ShouldStartWith("bdk1.");
        var encryption = app.Services.GetRequiredService<ISecretEncryptionService>();
        (await encryption.DecryptAsync(encrypted, Purpose)).Value.ShouldBe(Plaintext);
        (await encryption.DecryptAsync(encrypted, "another")).IsFailure.ShouldBeTrue();
        (await store.ListAsync()).Value.Items.ShouldBeEmpty();
        Audit(audit).ShouldContain("encrypt-string by manager on This host");
        var observations = Audit(audit) + await sut.GetStringAsync(Page);
        observations.ShouldNotContain(Purpose);
        observations.ShouldNotContain("demo+");
        observations.ShouldNotContain(encrypted);
        (await PostAsync(sut, Page + "/decrypt-string", token, ("ciphertext", encrypted))).StatusCode.ShouldBe(HttpStatusCode.NotFound);
    }

    /// <summary>Rejects missing access or antiforgery tokens before reaching the encryption service.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptString_Requires</code></example>
    [Theory]
    [InlineData(null, "Manage", HttpStatusCode.Forbidden)]
    [InlineData("secret-reader", "Manage", HttpStatusCode.Forbidden)]
    [InlineData("manager", null, HttpStatusCode.Forbidden)]
    [InlineData("manager", "Manage", HttpStatusCode.BadRequest)]
    public async Task EncryptString_RequiresManagementAndAntiforgery(string role, string policy, HttpStatusCode expected)
    {
        var encryption = Substitute.For<ISecretEncryptionService>();
        await using var app = await StartAsync(services =>
        {
            services.AddSecrets(s => s.WithInMemory(m => m.WithEncryption()).WithDashboard(d => d.WithManagementPolicy(policy)));
            services.AddSingleton(encryption);
        });
        using var sut = Client(app, role);
        var page = await sut.GetStringAsync(Page);
        if (expected == HttpStatusCode.Forbidden)
        {
            page.ShouldNotContain("id=\"secret-encrypt-dialog\"");
            page.ShouldNotContain("Encrypt string");
        }

        using var rejected = await PostAsync(sut, Action, null, ("purpose", "test"), ("plaintext", "synthetic"));

        rejected.StatusCode.ShouldBe(expected);
        rejected.Headers.CacheControl.NoStore.ShouldBeTrue();
        encryption.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>Checks that unsupported stores and disabled encryption never send the submitted text back.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptString_Unavailable</code></example>
    [Theory]
    [InlineData(true, "SecretEncryptionDisabled")]
    [InlineData(false, "SecretUnsupported")]
    public async Task EncryptString_UnavailableProvider_HidesFormAndRejectsDirectPost(bool memory, string reason)
    {
        await using var app = await StartAsync(services => services.AddSecrets(s =>
        {
            if (memory) { s.WithInMemory(); }
            else { s.WithEnvironment("DASHBOARD_TEST_"); }

            s.WithDashboard(d => d.WithManagementPolicy("Manage"));
        }));
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, Page);
        (await sut.GetStringAsync(Page)).ShouldNotContain("Encrypt string");

        using var response = await PostAsync(sut, Action, token, ("purpose", "test"), ("plaintext", "synthetic"));

        response.StatusCode.ShouldBe(HttpStatusCode.Conflict);
        (await response.Content.ReadAsStringAsync()).ShouldBe(reason);
    }

    /// <summary>Confirms database readiness gates both the button and direct encryption calls.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptString_Waits</code></example>
    [Fact]
    public async Task EncryptString_WaitsForDatabaseBeforeAccessingKeys()
    {
        var repository = Substitute.For<IManagedSecretRepository, ISecretKeyRepository>();
        repository.CheckReady().Returns(SecretFailure.Of("SecretsNotReady"));
        var options = new ManagedSecretsOptions();
        options.SelectCertificate("wrapper", []);
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithManagedStore("Test", _ => repository, options, "store")
            .WithDashboard(d => d.WithManagementPolicy("Manage"))));
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, Page);
        var html = await sut.GetStringAsync(Page);
        Regex.Match(html, "<button[^>]*data-bs-target=\"#secret-encrypt-dialog\"[^>]*>").Value.ShouldContain("disabled");
        (await sut.GetStringAsync(Page + "/content")).ShouldContain("data-can-encrypt=\"false\"");

        using var response = await PostAsync(sut, Action, token, ("purpose", "test"), ("plaintext", "synthetic"));

        response.StatusCode.ShouldBe(HttpStatusCode.ServiceUnavailable);
        (await response.Content.ReadAsStringAsync()).ShouldBe("SecretsNotReady");
        await ((ISecretKeyRepository)repository).DidNotReceiveWithAnyArgs().ReadKeyAsync(default);
    }

    /// <summary>Checks exact field counts and the application's UTF-8 limits without reflecting invalid input.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~EncryptString_Validates</code></example>
    [Fact]
    public async Task EncryptString_ValidatesFieldsAndUtf8Limits()
    {
        await using var app = await StartAsync(services => services.AddSecrets(s => s.WithInMemory(m => m.WithEncryption())
            .WithDashboard(d => d.WithManagementPolicy("Manage"))));
        using var sut = Client(app, "manager");
        var token = await TokenAsync(sut, Page);

        (await PostAsync(sut, Action, token, ("purpose", "test"))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        (await PostAsync(sut, Action, token, ("plaintext", "synthetic"), ("purpose", " "))).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var duplicate = new FormUrlEncodedContent([new("__RequestVerificationToken", token), new("purpose", "first"),
            new("purpose", "second"), new("plaintext", "synthetic")]);
        (await sut.PostAsync(Action, duplicate)).StatusCode.ShouldBe(HttpStatusCode.BadRequest);
        using var oversized = await PostAsync(sut, Action, token, ("plaintext", "synthetic"), ("purpose", new string('é', 129)));
        oversized.StatusCode.ShouldBe(HttpStatusCode.RequestEntityTooLarge);
        (await oversized.Content.ReadAsStringAsync()).ShouldBe("SecretTooLarge");
        (await PostAsync(sut, Action, token, ("plaintext", ""), ("purpose", new string('é', 128)))).EnsureSuccessStatusCode();
    }
}
