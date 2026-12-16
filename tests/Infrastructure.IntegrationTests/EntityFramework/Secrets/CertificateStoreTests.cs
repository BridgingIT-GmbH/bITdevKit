// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.EntityFramework.Secrets;

using System.Security.Cryptography;
using BridgingIT.DevKit.Infrastructure.IntegrationTests.Secrets;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

public abstract partial class RelationalSecretsTests
{
    /// <summary>Measures the actual wrapper lookups across a full page and a second partial page.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CertificateBatches</code></example>
    [Fact]
    public async Task CertificateBatches_MigrationAndReload_ResolveOneKeyPerPage()
    {
        await using (var source = await this.StartAsync(ef => ef.WithEncryption(false)))
        {
            for (var index = 0; index < 101; index++)
            {
                (await source.Service.SetAsync($"Shipping--Key{index:D3}", $"value-{index}")).IsSuccess.ShouldBeTrue();
            }
        }

        using var certificate = CertificateEncryptionTests.Issue();
        await using var sut = await this.StartAsync(ef => ef.WithEncryptionCertificate("current").WithConfigurationProvider(),
            customize: builder => builder.Services.AddCertificates(c => c.Add("current", b => b.FromCertificate(certificate))));
        sut.Configuration["Shipping:Key000"].ShouldBeNull();
        sut.Traffic.Reads.Clear();

        var result = await sut.Service.ReEncryptAllAsync();

        result.IsSuccess.ShouldBeTrue();
        result.Value.Migrated.ShouldBe(101);
        result.Value.Failed.ShouldBe(0);
        // One preflight lookup, then one per migration page. Provisioning also issues an INSERT.
        sut.Traffic.Reads.Count(sql => sql.Contains("__Secrets_EncryptionKeys") && !sql.Contains("INSERT")).ShouldBe(3);
        sut.Traffic.Reads.Clear();
        ((IConfigurationRoot)sut.Configuration).Reload();

        sut.Configuration["Shipping:Key000"].ShouldBe("value-0");
        sut.Configuration["Shipping:Key099"].ShouldBe("value-99");
        sut.Configuration["Shipping:Key100"].ShouldBe("value-100");
        sut.Traffic.Reads.Count(sql => sql.Contains("__Secrets_EncryptionKeys")).ShouldBe(2);
        sut.Traffic.Reads.Count.ShouldBe(4);

        // A later reload must check the current wrapper again and withdraw the entire snapshot on failure.
        await using var db = this.OpenDatabase();
        (await db.SecretEncryptionKeys.ExecuteDeleteAsync()).ShouldBe(1);
        ((IConfigurationRoot)sut.Configuration).Reload();
        sut.Configuration["Shipping:Key000"].ShouldBeNull();
        sut.Configuration["Shipping:Key100"].ShouldBeNull();
        (await db.SecretEncryptionKeys.AnyAsync()).ShouldBeFalse();
    }

    /// <summary>Validates the required schema without provisioning a key or probing individual secrets.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~CheckHealthAsync_KeyTableMissing</code></example>
    [Fact]
    public async Task CheckHealthAsync_KeyTableMissing_FailsOnlyForCertificateModeAndRecovers()
    {
        using var certificate = CertificateEncryptionTests.Issue();
        await using var sut = await this.StartAsync(ef => ef.WithEncryption(),
            bootstrap: config => config["Secrets:Encryption:CertificateName"] = "current",
            customize: builder => builder.Services.AddCertificates(c => c.Add("current", b => b.FromCertificate(certificate))));
        var checks = sut.Services.GetRequiredService<HealthCheckService>();
        await using var db = this.OpenDatabase();
        sut.Traffic.Reads.Clear();

        (await CheckAsync()).ShouldBe(HealthStatus.Healthy);
        sut.Traffic.Reads.Single().ShouldContain("__Secrets_EncryptionKeys");
        (await db.SecretEncryptionKeys.AnyAsync()).ShouldBeFalse();
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer()
            ? "EXEC sp_rename 'dbo.__Secrets_EncryptionKeys', '__Secrets_Offline'"
            : "ALTER TABLE \"__Secrets_EncryptionKeys\" RENAME TO \"__Secrets_Offline\"");
        (await CheckAsync()).ShouldBe(HealthStatus.Unhealthy);
        await using var plain = await this.StartAsync(ef => ef.WithEncryption(false));
        (await plain.Provider.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        var keys = new Dictionary<string, byte[]> { ["current"] = RandomNumberGenerator.GetBytes(32) };
        await using var symmetric = await this.StartAsync(ef => ef.WithEncryption(true, "current", keys));
        (await symmetric.Provider.CheckHealthAsync()).IsSuccess.ShouldBeTrue();
        await db.Database.ExecuteSqlRawAsync(db.Database.IsSqlServer()
            ? "EXEC sp_rename 'dbo.__Secrets_Offline', '__Secrets_EncryptionKeys'"
            : "ALTER TABLE \"__Secrets_Offline\" RENAME TO \"__Secrets_EncryptionKeys\"");

        (await CheckAsync()).ShouldBe(HealthStatus.Healthy);
        (await db.SecretEncryptionKeys.AnyAsync()).ShouldBeFalse();

        async Task<HealthStatus> CheckAsync() =>
            (await checks.CheckHealthAsync(entry => entry.Name == "Secrets")).Entries["Secrets"].Status;
    }

    /// <summary>Rejects an inconsistent key ID even when the previous row supplied a valid key.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ConfigurationReload_MismatchedKeyId</code></example>
    [Fact]
    public async Task ConfigurationReload_MismatchedKeyId_WithdrawsTheWholeSnapshot()
    {
        using var certificate = CertificateEncryptionTests.Issue();
        await using var sut = await this.StartAsync(ef => ef.WithEncryptionCertificate("current").WithConfigurationProvider(),
            customize: builder => builder.Services.AddCertificates(c => c.Add("current", b => b.FromCertificate(certificate))));
        (await sut.Service.SetAsync("first", "one")).IsSuccess.ShouldBeTrue();
        (await sut.Service.SetAsync("second", "two")).IsSuccess.ShouldBeTrue();
        sut.Configuration["second"].ShouldBe("two");
        await using var db = this.OpenDatabase();
        var id = await db.SecretNames.Where(name => name.Name == "second").Select(name => name.SecretId).SingleAsync();
        await db.SecretVersions.Where(row => row.SecretId == id)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.EncryptionKeyId, "unexpected"));

        ((IConfigurationRoot)sut.Configuration).Reload();

        sut.Configuration["first"].ShouldBeNull();
        sut.Configuration["second"].ShouldBeNull();
    }

    /// <summary>Reads earlier encrypted values alongside plaintext writes when development encryption is disabled.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~ConfigurationReload_DisabledCertificateWrites</code></example>
    [Fact]
    public async Task ConfigurationReload_DisabledCertificateWrites_LoadsBothStorageFormats()
    {
        using var certificate = CertificateEncryptionTests.Issue();
        await using var sut = await this.StartAsync(ef => ef.WithEncryption(false).WithConfigurationProvider(),
            bootstrap: config => config["Secrets:Encryption:CertificateName"] = "current",
            customize: builder => builder.Services.AddCertificates(c => c.Add("current", b => b.FromCertificate(certificate))));
        await using var encrypted = await this.StartAsync(ef => ef.WithEncryptionCertificate("current"),
            customize: builder => builder.Services.AddCertificates(c => c.Add("current", b => b.FromCertificate(certificate))));
        (await encrypted.Service.SetAsync("old", "protected")).IsSuccess.ShouldBeTrue();
        (await sut.Service.SetAsync("development", "plain")).IsSuccess.ShouldBeTrue();

        ((IConfigurationRoot)sut.Configuration).Reload();

        sut.Configuration["development"].ShouldBe("plain");
        sut.Configuration["old"].ShouldBe("protected");
    }
}
