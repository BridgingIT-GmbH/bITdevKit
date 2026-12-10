// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Text.Json;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Verifies complete audit snapshots, in-place restoration, and JSON roundtripping.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AuditStateRecoveryTests</code></example>
public sealed class AuditStateRecoveryTests
{
    /// <summary>Restores every audit value without sharing mutable reason arrays with the snapshot.</summary>
    /// <example><code>suite.RestoreFrom_CompleteSnapshot_RestoresValuesAndCopiesReasons();</code></example>
    [Fact]
    public void RestoreFrom_CompleteSnapshot_RestoresValuesAndCopiesReasons()
    {
        var source = new AuditState();
        source.SetCreated("creator", "Created description");
        source.SetUpdated("editor", "Edit reason");
        source.UpdatedDescription = "Updated description";
        source.SetDeactivated("operator", "Deactivate reason");
        source.DeactivatedDescription = "Deactivated description";
        source.SetDeleted("deleter", "Delete reason");
        source.DeletedDescription = "Deleted description";
        var snapshot = source.Copy();
        var expected = Json(snapshot);
        var sut = source;
        sut.SetActivated("restorer", "Activate reason");
        sut.SetUndeleted("restorer", "Restore reason");
        sut.UpdatedDescription = "Changed";
        sut.DeactivatedDescription = "Changed";
        sut.DeletedDescription = "Changed";

        sut.RestoreFrom(snapshot);

        sut.ShouldBeSameAs(source);
        Json(sut).ShouldBe(expected);
        sut.UpdatedReasons.ShouldNotBeSameAs(snapshot.UpdatedReasons);
        sut.DeactivatedReasons.ShouldNotBeSameAs(snapshot.DeactivatedReasons);
        snapshot.UpdatedReasons[0] = "Changed snapshot";
        snapshot.DeactivatedReasons[0] = "Changed snapshot";
        Json(sut).ShouldBe(expected);
    }

    /// <summary>Preserves all audit values through the configured DevKit JSON resolver.</summary>
    /// <example><code>suite.Json_CompleteAuditState_RoundTripsAllValues();</code></example>
    [Fact]
    public void Json_CompleteAuditState_RoundTripsAllValues()
    {
        var source = new AuditState();
        source.SetCreated("creator", "Created");
        source.SetUpdated("editor", "Updated");
        source.SetDeactivated("operator", "Paused");
        source.SetDeleted("deleter", "Removed");
        var options = DefaultJsonSerializerOptions.Create();
        var expected = Json(source);

        var sut = JsonSerializer.Deserialize<AuditState>(expected, options);

        Json(sut).ShouldBe(expected);
    }

    /// <summary>Rejects a null snapshot without modifying existing audit values.</summary>
    /// <example><code>suite.RestoreFrom_NullSnapshot_LeavesValuesUnchanged();</code></example>
    [Fact]
    public void RestoreFrom_NullSnapshot_LeavesValuesUnchanged()
    {
        var sut = new AuditState();
        sut.SetCreated("creator");
        var before = Json(sut);

        Should.Throw<ArgumentNullException>(() => sut.RestoreFrom(null));

        Json(sut).ShouldBe(before);
    }

    private static string Json(AuditState state) => JsonSerializer.Serialize(state, DefaultJsonSerializerOptions.Create());
}
