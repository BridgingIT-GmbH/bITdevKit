// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.ActiveEntity;

using System.Text.Json;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Verifies audit cleanup when a subsequent behavior rejects or throws before persistence.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityAuditStateBehaviorTests</code></example>
public sealed class ActiveEntityAuditStateBehaviorTests
{
    /// <summary>Restores the audit state when a later before-write behavior rejects the operation.</summary>
    /// <example><code>await suite.Write_RejectedBehavior_RestoresAuditWithoutCallingProvider("delete");</code></example>
    [Theory]
    [InlineData("insert")]
    [InlineData("update")]
    [InlineData("upsert")]
    [InlineData("delete")]
    [InlineData("deleteById")]
    public async Task Write_RejectedBehavior_RestoresAuditWithoutCallingProvider(string operation)
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<Entry, Guid>>();
        var rejected = Substitute.For<IActiveEntityBehavior<Entry>>();
        var failure = Task.FromResult(Result.Failure(new ValidationError("Rejected.")));
        var entry = new Entry { Id = Guid.NewGuid() };
        rejected.BeforeInsertAsync(entry, Arg.Any<CancellationToken>()).Returns(failure);
        rejected.BeforeUpdateAsync(entry, Arg.Any<CancellationToken>()).Returns(failure);
        rejected.BeforeUpsertAsync(entry, Arg.Any<CancellationToken>()).Returns(failure);
        rejected.BeforeDeleteAsync(entry, Arg.Any<CancellationToken>()).Returns(failure);
        provider.FindOneAsync(entry.Id, null, Arg.Any<CancellationToken>()).Returns(Result<Entry>.Success(entry));
        var original = entry.AuditState;
        var before = Json(original);
        var sut = new ActiveEntityContext<Entry, Guid>(provider, [new ActiveEntityAuditStateBehavior<Entry>(), rejected]);

        IResult result = operation switch
        {
            "insert" => await entry.InsertAsync(sut),
            "update" => await entry.UpdateAsync(sut),
            "upsert" => await entry.UpsertAsync(sut),
            "delete" => await entry.DeleteAsync(sut),
            _ => await Entry.DeleteAsync(sut, entry.Id)
        };

        result.IsFailure.ShouldBeTrue();
        entry.AuditState.ShouldBeSameAs(original);
        Json(entry.AuditState).ShouldBe(before);
        await provider.DidNotReceive().InsertAsync(entry, Arg.Any<ActiveEntityCallbackOptions<Entry, Guid>>(), Arg.Any<CancellationToken>());
        await provider.DidNotReceive().UpdateAsync(entry, Arg.Any<ActiveEntityCallbackOptions<Entry, Guid>>(), Arg.Any<CancellationToken>());
        await provider.DidNotReceive().UpsertAsync(entry, Arg.Any<ActiveEntityCallbackOptions<Entry, Guid>>(), Arg.Any<CancellationToken>());
        await provider.DidNotReceive().DeleteAsync(entry, Arg.Any<ActiveEntityCallbackOptions<Entry, Guid>>(), Arg.Any<CancellationToken>());
    }

    /// <summary>Restores audit values before propagating a cancellation from another behavior.</summary>
    /// <example><code>await suite.Delete_BehaviorCancelled_RestoresAudit();</code></example>
    [Fact]
    public async Task Delete_BehaviorCancelled_RestoresAudit()
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<Entry, Guid>>();
        var next = Substitute.For<IActiveEntityBehavior<Entry>>();
        var entry = new Entry();
        var original = entry.AuditState;
        var before = Json(original);
        next.BeforeDeleteAsync(entry, Arg.Any<CancellationToken>()).Returns(Task.FromException<Result>(new OperationCanceledException()));
        var sut = new ActiveEntityContext<Entry, Guid>(provider, [new ActiveEntityAuditStateBehavior<Entry>(), next]);

        await Should.ThrowAsync<OperationCanceledException>(() => entry.DeleteAsync(sut));

        entry.AuditState.ShouldBeSameAs(original);
        Json(entry.AuditState).ShouldBe(before);
    }

    private static string Json(AuditState state) => JsonSerializer.Serialize(state, DefaultJsonSerializerOptions.Create());

    /// <summary>Provides an auditable entity for pipeline-only regression tests.</summary>
    /// <example><code>var entry = new Entry();</code></example>
    public sealed class Entry : ActiveEntity<Entry, Guid>, IAuditable
    {
        /// <summary>Gets or sets the state restored after rejection.</summary>
        /// <example><code>var created = entry.AuditState.CreatedDate;</code></example>
        public AuditState AuditState { get; set; } = new();
    }
}
