// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Secrets;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks that integrations can consume credentials without depending on the Secrets runtime.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SecretsPackageTests</code></example>
public sealed class SecretsPackageTests
{
    /// <summary>Keeps the registration and management services together and the shared packages independent.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~PackageReferences</code></example>
    [Fact]
    public void PackageReferences_SeparateSecretStorageFromConsumers()
    {
        var sut = typeof(SecretsBuilder).Assembly;
        var utilities = typeof(CertificatesBuilder).Assembly;
        var abstractions = typeof(IResult).Assembly;

        sut.GetName().Name.ShouldBe("BridgingIT.DevKit.Common.Secrets");
        typeof(SecretsServiceCollectionExtensions).Assembly.ShouldBe(sut);
        typeof(SecretProvider).Assembly.ShouldBe(sut);
        typeof(ISecretService).Assembly.ShouldBe(sut);
        typeof(SecretEncryption).Assembly.ShouldBe(sut);
        typeof(SecretRecord).Assembly.ShouldBe(abstractions);
        typeof(ISecretChangeSource).Assembly.ShouldBe(abstractions);
        typeof(ISecretProvider).Assembly.ShouldBe(utilities);
        utilities.GetReferencedAssemblies().ShouldNotContain(reference => reference.Name == sut.GetName().Name);
        abstractions.GetReferencedAssemblies().ShouldNotContain(reference => reference.Name == sut.GetName().Name);
    }

    /// <summary>Ensures a dependent integration sees one signal per committed change even after repeated registration.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ChangeSource_</code></example>
    [Fact]
    public async Task ChangeSource_RepeatedRegistration_SignalsOnlyCommittedWrites()
    {
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithInMemory().AllowSecretOperations());
        services.AddSecrets();
        await using var host = services.BuildServiceProvider();
        var sut = host.GetServices<ISecretChangeSource>().Single();
        var changes = new List<string>();
        sut.Changed += changes.Add;
        var service = host.GetRequiredService<ISecretService>();

        var saved = await service.SetAsync("shipping-key", "test");
        var rejected = await service.SetAsync("shipping-key", "another", expectedRevision: "");

        saved.IsSuccess.ShouldBeTrue();
        rejected.IsFailure.ShouldBeTrue();
        changes.ShouldBe(["shipping-key"]);
    }
}
