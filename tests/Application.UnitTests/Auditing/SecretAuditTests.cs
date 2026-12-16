namespace BridgingIT.DevKit.Application.UnitTests.Auditing;

using System.Text;
using Application.Auditing;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Checks Secrets operations against original DevKit audit documents.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SecretAuditTests</code></example>
public sealed class SecretAuditTests
{
    private const string Name = "private-shipping-name";
    private const string Value = "private-value-7092";

    /// <summary>A shared backend load, a cache hit and an explicit refresh each retain caller-level evidence.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_SharedLoad</code></example>
    [Fact]
    public async Task GetAsync_SharedLoadAndCacheHit_RecordsEachCallerOnce()
    {
        // Arrange
        var calls = 0;
        var load = new TaskCompletionSource<Result<SecretRecord>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithFactory((_, _, _) =>
        {
            Interlocked.Increment(ref calls);
            return load.Task;
        }).WithCache(cache => cache.Enabled()).WithAuditing());
        services.AddAuditing();
        await using var host = services.BuildServiceProvider(validateScopes: true);
        var sut = host.GetRequiredService<ISecretProvider>();

        // Act
        var first = sut.GetAsync(Name);
        var second = sut.GetAsync(Name.ToUpperInvariant());
        load.SetResult(Result<SecretRecord>.Success(SecretRecord.FromText(Name, Value)));
        (await first).Value.Reveal().ShouldBe(Value);
        (await second).Value.Reveal().ShouldBe(Value);
        (await sut.GetValueAsync(Name, false)).Value.Reveal().ShouldBe(Encoding.UTF8.GetBytes(Value));
        calls.ShouldBe(1);
        (await host.GetRequiredService<ISecretService>().RefreshAsync(Name)).IsSuccess.ShouldBeTrue();

        // Assert
        calls.ShouldBe(2);
        var records = await AuditFeatureAdapterTests.Records(host);
        records.Select(r => r.Key).Order().ShouldBe(["secrets.get", "secrets.get", "secrets.get_value", "secrets.refresh"]);
        foreach (var record in records)
        {
            record.Kind.ShouldBe("SecretRead");
            record.Outcome.ShouldBe(AuditOutcome.Succeeded);
            record.Actions.ShouldBeEmpty();
            record.Resources.ShouldHaveSingleItem().ShouldBe(new AuditResourceReference("Secret", SecretAudit.ResourceId(Name)));
            AssertSafe(record);
        }

        await using var scope = host.CreateAsyncScope();
        var snapshot = await scope.ServiceProvider.GetRequiredService<AuditDiagnosticsService>().GetSnapshotAsync();
        snapshot.Observations["BoundaryAdmitted.Secrets"].ShouldBe(4);
        snapshot.Registrations.Count(r => r.Feature == "Secrets" && r.Selection == "selected").ShouldBe(2);
    }

    /// <summary>Nested actions retain the host actor and classify the caller's final results without copying payloads.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithAuditing_ExistingExecution</code></example>
    [Fact]
    public async Task WithAuditing_ExistingExecution_JoinsAndRedactsReadsAndWrites()
    {
        // Arrange
        var services = new ServiceCollection();
        var user = Substitute.For<ICurrentUserAccessor>();
        user.IsAuthenticated.Returns(true);
        user.UserId.Returns("operator-7");
        services.AddSingleton(user);
        services.AddAuditing();
        services.AddSecrets(s => s.WithInMemory().AllowSecretOperations().WithAuditing());
        await using var host = services.BuildServiceProvider(validateScopes: true);
        await using var scope = host.CreateAsyncScope();
        var audit = scope.ServiceProvider.GetRequiredService<IAuditContext>();
        var sut = host.GetRequiredService<ISecretService>();
        var reader = host.GetRequiredService<ISecretProvider>();
        var bytes = Encoding.UTF8.GetBytes(Value);

        // Act
        await using (var root = audit.BeginScope(options => options.Key("shipping.rotate")))
        {
            var text = await sut.SetAsync(Name, Value, isSecret: false, description: "private-description");
            (await reader.GetDisplayValueAsync(Name, text.Value.Version)).Value.ShouldBe(Value);
            (await sut.SetAsync(Name, bytes, contentType: "private-content-type")).IsSuccess.ShouldBeTrue();
            (await reader.GetBinaryAsync(Name)).Value.Reveal().ShouldBe(bytes);
            SecretFailure.Code(await reader.GetAsync(Name)).ShouldBe("SecretTypeMismatch");
            SecretFailure.Code(await reader.GetDisplayValueAsync(Name, "private-version")).ShouldBe("SecretDenied");
            SecretFailure.Code(await sut.DeleteAsync(Name, "private-revision")).ShouldBe("SecretConflict");
            (await sut.DisableAsync(Name)).IsSuccess.ShouldBeTrue();
            (await sut.EnableAsync(Name)).IsSuccess.ShouldBeTrue();
            (await sut.DeleteAsync(Name)).IsSuccess.ShouldBeTrue();
            SecretFailure.Code(await reader.GetAsync(Name)).ShouldBe("SecretMissing");
            root.Complete();
        }

        // Assert
        var record = (await AuditFeatureAdapterTests.Records(host)).ShouldHaveSingleItem();
        record.Key.ShouldBe("shipping.rotate");
        record.Actor.UserId.ShouldBe("operator-7");
        record.Actions.Select(a => a.Key).ShouldBe(["secrets.set", "secrets.display", "secrets.set_binary",
            "secrets.get_binary", "secrets.get", "secrets.display", "secrets.delete", "secrets.disable",
            "secrets.enable", "secrets.delete", "secrets.get"]);
        record.Actions.All(a => a.Feature == "Secrets" && a.Resources.Single().Id == SecretAudit.ResourceId(Name)).ShouldBeTrue();
        record.Actions[2].Details["secrets.version"].Data.GetString().ShouldBe(record.Actions[3].Details["secrets.version"].Data.GetString());
        record.Actions.Where(a => a.Outcome == AuditOutcome.Rejected).Select(a => a.Details["secrets.result"].Data.GetString())
            .ShouldBe(["SecretTypeMismatch", "SecretDenied", "SecretConflict", "SecretMissing"]);
        AssertSafe(record);
    }

    /// <summary>Global auditable operations do not change provider access or include caller-supplied key material.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithAuditing_ReadOnlyStore</code></example>
    [Fact]
    public async Task WithAuditing_ReadOnlyStore_ReportsDenialsAndStoreFailures()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddAuditing();
        services.AddSecrets(s => s.WithFactory((_, _, _) => throw new InvalidOperationException(Value)).WithAuditing());
        await using var host = services.BuildServiceProvider(validateScopes: true);
        var sut = host.GetRequiredService<ISecretService>();
        var reader = host.GetRequiredService<ISecretProvider>();

        // Act
        SecretFailure.Code(await sut.SetAsync(Name, Value)).ShouldBe("SecretDenied");
        SecretFailure.Code(await sut.RestoreVersionAsync(Name, "private-version")).ShouldBe("SecretDenied");
        SecretFailure.Code(await sut.RecoverAsync(Name)).ShouldBe("SecretDenied");
        SecretFailure.Code(await sut.ReEncryptAllAsync()).ShouldBe("SecretDenied");
        SecretFailure.Code(await sut.RewrapEncryptionKeyAsync()).ShouldBe("SecretDenied");
        SecretFailure.Code(await sut.MigrateToCertificateAsync(null)).ShouldBe("SecretDenied");
        SecretFailure.Code(await reader.GetAsync(Name)).ShouldBe("SecretUnavailable");
        SecretFailure.Code(await reader.GetAsync("private/invalid")).ShouldBe("SecretInvalidName");

        // Assert
        var records = await AuditFeatureAdapterTests.Records(host);
        records.Length.ShouldBe(8);
        var writes = records.Where(r => r.Kind == "SecretWrite").ToArray();
        writes.Length.ShouldBe(6);
        writes.All(r => r.Outcome == AuditOutcome.Rejected && r.Details["secrets.result"].Data.GetString() == "SecretDenied").ShouldBeTrue();
        writes.Count(r => r.Resources.IsEmpty).ShouldBe(3);
        records.Single(r => r.Outcome == AuditOutcome.Failed).Details["secrets.result"].Data.GetString().ShouldBe("SecretUnavailable");
        records.Single(r => r.Details["secrets.result"].Data.GetString() == "SecretInvalidName").Resources.ShouldBeEmpty();
        foreach (var record in records)
        {
            AssertSafe(record);
        }
    }

    /// <summary>Partial batch failures stay visible without disclosing names or backend diagnostics.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ReEncryptAllAsync_PartialFailure</code></example>
    [Fact]
    public async Task ReEncryptAllAsync_PartialFailure_ReportsCountWithoutFailedNames()
    {
        // Arrange
        var store = Substitute.For<ISecretStore>();
        store.Capabilities.Returns(new SecretCapabilities(ReEncrypt: true));
        store.CheckReady().Returns(Result.Success());
        var report = new SecretMigrationReport(2, 0, 1, [Name], new Dictionary<string, string> { [Name] = Value });
        store.ReEncryptAllAsync(Arg.Any<CancellationToken>()).Returns(Result<SecretMigrationReport>.Success(report));
        var services = new ServiceCollection();
        services.AddAuditing();
        services.AddSecrets(s => s.WithStore("Custom", _ => store).WithAuditing().AllowSecretOperations());
        await using var host = services.BuildServiceProvider(validateScopes: true);
        var sut = host.GetRequiredService<ISecretService>();

        // Act
        var result = await sut.ReEncryptAllAsync();

        // Assert
        result.Value.ShouldBeSameAs(report);
        var record = (await AuditFeatureAdapterTests.Records(host)).ShouldHaveSingleItem();
        record.Outcome.ShouldBe(AuditOutcome.Failed);
        record.Details["secrets.result"].Data.GetString().ShouldBe("MigrationIncomplete");
        record.Details["secrets.failed"].Data.GetInt32().ShouldBe(1);
        AssertSafe(record);
    }

    /// <summary>Each boundary respects the host switch, local selection, suppression and registration order.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithAuditing_Selection</code></example>
    [Theory]
    [InlineData(true, true, false, "secrets.get")]
    [InlineData(true, false, true, "secrets.set")]
    [InlineData(true, false, false, null)]
    [InlineData(false, true, true, null)]
    [InlineData(true, null, null, null)]
    public async Task WithAuditing_Selection_CapturesOnlyEnabledOperations(bool enabled, bool? reads, bool? writes, string expected)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithInMemory().AllowSecretOperations());
        if (reads.HasValue)
        {
            services.AddSecrets(s => s.WithAuditing(reads.Value, writes.Value));
        }

        services.AddAuditing(o => o.Enabled(enabled));
        await using var host = services.BuildServiceProvider(validateScopes: true);
        await using var scope = host.CreateAsyncScope();
        var sut = host.GetRequiredService<ISecretProvider>();
        var manager = host.GetRequiredService<ISecretService>();

        // Act
        (await manager.SetAsync(Name, Value)).IsSuccess.ShouldBeTrue();
        (await sut.GetAsync(Name)).Value.Reveal().ShouldBe(Value);
        (await sut.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        using (scope.ServiceProvider.GetRequiredService<IAuditContext>().Suppress())
        {
            (await manager.SetAsync(Name, Value)).IsSuccess.ShouldBeTrue();
            (await sut.GetAsync(Name)).Value.Reveal().ShouldBe(Value);
        }

        // Assert
        var records = await AuditFeatureAdapterTests.Records(host);
        records.Select(r => r.Key).ShouldBe(expected == null ? Array.Empty<string>() : [expected]);
    }

    /// <summary>Missing or unavailable recording cannot block credentials or retry a mutation.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~WithAuditing_UnavailableRecorder</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithAuditing_UnavailableRecorder_PreservesBusinessResults(bool broken)
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddSecrets(s => s.WithInMemory().WithAuditing().AllowSecretOperations());
        if (broken)
        {
            services.AddScoped<IAuditContext>(_ => throw new InvalidOperationException());
        }

        await using var host = services.BuildServiceProvider(validateScopes: true);
        var sut = host.GetRequiredService<ISecretService>();

        // Act
        var write = await sut.SetAsync(Name, Value, expectedRevision: "");
        var read = await host.GetRequiredService<ISecretProvider>().GetAsync(Name);

        // Assert
        write.IsSuccess.ShouldBeTrue();
        read.Value.Reveal().ShouldBe(Value);
        read.Value.Info.Revision.ShouldBe(write.Value.Revision);
    }

    /// <summary>Audit capture preserves cancellation rather than substituting a provider failure.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~GetAsync_CanceledCredentialRead</code></example>
    [Fact]
    public async Task GetAsync_CanceledCredentialRead_RecordsCancellation()
    {
        // Arrange
        var services = new ServiceCollection();
        services.AddAuditing();
        services.AddSecrets(s => s.WithInMemory().WithAuditing());
        await using var host = services.BuildServiceProvider(validateScopes: true);
        var sut = host.GetRequiredService<ISecretProvider>();
        var token = new CancellationToken(canceled: true);

        // Act
        var exception = await Should.ThrowAsync<OperationCanceledException>(() => sut.GetAsync(Name, token));

        // Assert
        exception.CancellationToken.ShouldBe(token);
        var record = (await AuditFeatureAdapterTests.Records(host)).ShouldHaveSingleItem();
        record.Outcome.ShouldBe(AuditOutcome.Canceled);
        AssertSafe(record);
    }

    private static void AssertSafe(AuditRecord record)
    {
        var document = Encoding.UTF8.GetString(AuditRecordCodec.Encode(record));
        document.ShouldNotContain("private", Case.Insensitive);
        document.ShouldNotContain(Convert.ToBase64String(Encoding.UTF8.GetBytes(Value)));
    }
}
