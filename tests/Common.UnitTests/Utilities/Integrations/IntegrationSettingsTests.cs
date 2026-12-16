// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks composition, cancellation and nested dependencies independently of any one provider.</summary>
/// <example><code>dotnet test --filter IntegrationPhase=01</code></example>
[Trait("IntegrationPhase", "01")]
public sealed class IntegrationSettingsTests
{
    /// <summary>Verifies explicit false and independent option snapshots across compatible modules.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Resolve_ExplicitFalse</code></example>
    [Fact]
    public void Resolve_ExplicitFalseAndCompatibleModules_SnapshotsSettings()
    {
        var sut = new OptionsPatch();
        sut.Set("Enabled", false);
        var settings = new ConfigurationManager { ["Enabled"] = "true", ["Name"] = "shipping" };
        var first = IntegrationSettings.Resolve(new Settings(), settings, sut, sut);
        sut.Set("Enabled", true);
        settings["Name"] = "changed";
        first.Value.Enabled.ShouldBeFalse();
        first.Value.Name.ShouldBe("shipping");
    }

    /// <summary>Rejects conflicts without recording the conflicting value or evaluating a source.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Resolve_Conflict</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Resolve_Conflict_IsIndependentOfOrder(bool reverse)
    {
        var first = new OptionsPatch();
        first.Set("Name", "shipping");
        var second = new OptionsPatch();
        second.Set("name", "sentinel");
        var source = Substitute.For<IConfiguration>();
        var sut = IntegrationSettings.Resolve(new Settings(), source, reverse ? [second, first] : [first, second]);

        var error = sut.Errors.Single().ShouldBeOfType<IntegrationError>();
        error.Message.ShouldNotContain("sentinel");
        error.Code.ShouldBe("ConfigurationConflict");
        source.DidNotReceive().GetChildren();
    }

    /// <summary>Verifies that transport and credential requirements apply independently to the selected client only.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Configure_ClientRequirements</code></example>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Configure_ClientRequirements_StayLocal(bool authentication, bool https)
    {
        var settings = new ConfigurationManager
        {
            ["HttpClients:partner:RequireAuthentication"] = (!authentication).ToString(),
            ["HttpClients:partner:RequireHttps"] = (!https).ToString()
        };
        await using var host = IntegrationTestHost.BuildHost(services =>
        {
            services.AddHttpClient("partner").Configure(settings, client => client.WithBaseAddress("https://partner.invalid/")
                .WithApiKey("test").RequireAuthentication(authentication).RequireHttps(https));
            services.AddHttpClient("stub").Configure(client => client.WithBaseAddress("http://stub.invalid/"));
        });

        var sut = host.Services.GetRequiredService<IHttpClientStatusProvider>();
        var partner = sut.GetStatus("partner").Value;
        var stub = sut.GetStatus("stub").Value;

        partner.ConfigurationError.ShouldBeFalse();
        partner.RequiresAuthentication.ShouldBe(authentication);
        partner.RequiresHttps.ShouldBe(https);
        stub.ConfigurationError.ShouldBeFalse();
        stub.RequiresAuthentication.ShouldBeFalse();
        stub.RequiresHttps.ShouldBeFalse();
    }

    /// <summary>Checks real reentry on a child path while allowing independent asynchronous contexts.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Enter_Independent</code></example>
    [Fact]
    public async Task Enter_IndependentFlows_RestoreTheirParent()
    {
        var source = new IntegrationTestHost.PendingSource<bool>();
        async Task ResolveAsync()
        {
            using var sut = LookupChain.Enter("Secrets", "shipping");
            sut.ShouldNotBeNull();
            await source.ReadAsync(CancellationToken.None);
            using var child = LookupChain.Enter("Certificates", "shipping");
            child.ShouldNotBeNull();
            LookupChain.Enter("secrets", "SHIPPING").ShouldBeNull();
        }

        var calls = Enumerable.Range(0, 10).Select(_ => ResolveAsync()).ToArray();
        source.Calls.ShouldBe(10);
        source.Release(true);
        await Task.WhenAll(calls);
        using var fresh = LookupChain.Enter("Secrets", "shipping");
        fresh.ShouldNotBeNull();
    }

    /// <summary>Ensures static cycles do not disclose the registration or key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ValidateReferences_Cycle</code></example>
    [Fact]
    public void ValidateReferences_Cycle_ReturnsOneSanitizedError()
    {
        var sut = LookupChain.ValidateReferences("HttpClients", "sentinel", (feature, name) =>
            feature == "HttpClients" ? [("AccessTokens", name)] : [("HttpClients", name.ToUpperInvariant())]);

        var error = sut.Errors.Single().ShouldBeOfType<IntegrationError>();
        error.Code.ShouldBe("CircularDependency");
        error.Message.ShouldNotContain("sentinel");
    }

    /// <summary>Preserves caller cancellation and discards remote exception text.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Boundary_</code></example>
    [Fact]
    public void Boundary_CancellationAndErrors_KeepCallerSemantics()
    {
        var exception = new HttpRequestException("sentinel", null, System.Net.HttpStatusCode.Forbidden);
        var sut = IntegrationError.FromException(exception, "HttpClients", "Test", default);
        sut.Code.ShouldBe("RemoteRejection");
        sut.Message.ShouldNotContain("sentinel");
        Should.Throw<OperationCanceledException>(() => IntegrationError.FromException(exception, "HttpClients", "Test", new CancellationToken(true)));
    }

    /// <summary>Represents simple serializable registration defaults.</summary>
    /// <example><code>var options = new Settings();</code></example>
    public sealed record Settings(bool Enabled = true, string Name = null);
}
