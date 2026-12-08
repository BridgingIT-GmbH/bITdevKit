// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.ActiveEntity;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Verifies routing and input handling for the ActiveEntity bulk entry points.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityBulkInsertTests</code></example>
[Collection(nameof(ActiveEntityBulkInsertTestCollection))]
public class ActiveEntityBulkInsertTests
{
    /// <summary>Verifies both context resolution paths dispatch to the native provider with the supplied token.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsertAsync_UsesSelectedNativeProvider</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task BulkInsertAsync_UsesSelectedNativeProvider(bool explicitContext)
    {
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        var provider = Substitute.For<IBulkEntryProvider>();
        var behavior = new RecordingOperation();
        var entity = new BulkEntry { Id = 1 };
        provider.BulkInsertAsync(Arg.Is<IReadOnlyList<BulkEntry>>(items => items.Count == 1 && items[0] == entity), ct)
            .Returns(Result<long>.Success(1));

        var prior = ActiveEntityConfigurator.GetGlobalServiceProvider();
        await using var services = new ServiceCollection()
            .AddSingleton<IActiveEntityEntityProvider<BulkEntry, int>>(provider)
            .AddSingleton<IActiveEntityBehavior<BulkEntry>>(behavior)
            .BuildServiceProvider();
        if (!explicitContext)
        {
            ActiveEntityConfigurator.SetGlobalServiceProvider(services);
        }

        try
        {
            var ctx = new ActiveEntityContext<BulkEntry, int>(provider, [behavior]);
            var result = explicitContext ? await BulkEntry.BulkInsertAsync(ctx, [entity], ct) : await BulkEntry.BulkInsertAsync([entity], ct);

            result.ShouldBeSuccess();
            result.Value.ShouldBe(1L);
            await provider.Received(1).BulkInsertAsync(Arg.Any<IReadOnlyList<BulkEntry>>(), ct);
            behavior.Operation.ShouldBe(nameof(BulkEntry.BulkInsertAsync));
            provider.ReceivedCalls().Select(call => call.GetMethodInfo().Name).ShouldBe([nameof(provider.BulkInsertAsync)]);
        }
        finally
        {
            if (!explicitContext)
            {
                ActiveEntityConfigurator.SetGlobalServiceProvider(prior ?? Substitute.For<IServiceProvider>());
            }
        }
    }

    /// <summary>Checks zero, invalid input, cancellation and unsupported behavior before any substitute provider call.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~BulkInsertAsync_InvalidOrUnsupportedBatch</code></example>
    [Fact]
    public async Task BulkInsertAsync_InvalidOrUnsupportedBatch_ReturnsBeforeProviderWrite()
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<BulkEntry, int>>();
        var sut = new ActiveEntityContext<BulkEntry, int>(provider, []);
        var unsupported = await BulkEntry.BulkInsertAsync(sut, [new BulkEntry()]);

        (await BulkEntry.BulkInsertAsync(sut, [])).Value.ShouldBe(0L);
        (await BulkEntry.BulkInsertAsync(sut, null)).HasError<InvalidInputError>().ShouldBeTrue();
        (await BulkEntry.BulkInsertAsync(sut, [null])).HasError<InvalidInputError>().ShouldBeTrue();
        await Should.ThrowAsync<OperationCanceledException>(() => BulkEntry.BulkInsertAsync(sut, [], new CancellationToken(true)));
        unsupported.HasError<ActiveEntityBulkInsertNotSupportedError>().ShouldBeTrue();
        provider.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>Represents a detached entity for the native dispatch tests.</summary>
    /// <example><code>var entry = new BulkEntry { Id = 1 };</code></example>
    public sealed class BulkEntry : ActiveEntity<BulkEntry, int>;

    /// <summary>Combines the standard provider and optional bulk contracts for a test double.</summary>
    /// <example><code>var provider = Substitute.For&lt;IBulkEntryProvider&gt;();</code></example>
    public interface IBulkEntryProvider : IActiveEntityEntityProvider<BulkEntry, int>, IActiveEntityBulkInsertProvider<BulkEntry>;

    private sealed class RecordingOperation : ActiveEntityBehaviorBase<BulkEntry>, IActiveEntityOperationBehavior<BulkEntry>
    {
        public string Operation { get; private set; }

        public Task<T> ExecuteAsync<T>(string operation, Func<Task<T>> next, CancellationToken cancellationToken = default)
        {
            this.Operation = operation;
            return next();
        }
    }
}

/// <summary>Isolates tests that temporarily set the global ActiveEntity service provider.</summary>
/// <example><code>[Collection(nameof(ActiveEntityBulkInsertTestCollection))]</code></example>
[CollectionDefinition(nameof(ActiveEntityBulkInsertTestCollection), DisableParallelization = true)]
public sealed class ActiveEntityBulkInsertTestCollection;
