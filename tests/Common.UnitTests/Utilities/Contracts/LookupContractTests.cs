// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common.UnitTests.Utilities.Contracts;

using NSubstitute;
using Shouldly;
using Xunit;

/// <summary>Checks how the optional lookup base passes requests and results through the application pipeline.</summary>
/// <example><code>await tests.FindAsync_PreservesFailureAndToken();</code></example>
public class LookupContractTests
{
    /// <summary>Checks that an unsuccessful lookup preserves its result and cancellation token.</summary>
    /// <example><code>await tests.FindAsync_PreservesFailureAndToken();</code></example>
    [Fact]
    public async Task FindAsync_PreservesFailureAndToken()
    {
        using var source = new CancellationTokenSource();
        var requester = Substitute.For<IRequester>();
        var query = new One("missing");
        var expected = Result<int>.Failure(new NotFoundError());
        requester.SendAsync((IRequest<int>)query, cancellationToken: source.Token).Returns(expected);
        var sut = new Lookup(requester, id => id == query.Id ? query : throw new InvalidOperationException());

        var result = await sut.FindAsync("missing", source.Token);

        result.Errors.Single().ShouldBeSameAs(expected.Errors.Single());
        await requester.Received(1).SendAsync((IRequest<int>)query, cancellationToken: source.Token);
    }

    /// <summary>Forwards empty collections and duplicates without imposing provider policy.</summary>
    /// <example><code>await tests.FindManyAsync_ForwardsUnmodifiedInputAndResults(false);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FindManyAsync_ForwardsUnmodifiedInputAndResults(bool empty)
    {
        using var source = new CancellationTokenSource();
        var requester = Substitute.For<IRequester>();
        string[] ids = empty ? [] : ["a", "a"];
        int[] values = empty ? [] : [7, 7];
        requester.SendAsync(Arg.Is<IRequest<IReadOnlyList<int>>>(x => ((Many)x).Ids == ids), cancellationToken: source.Token)
            .Returns(Result<IReadOnlyList<int>>.Success(values));
        var sut = new Lookup(requester, id => new One(id));

        var result = await sut.FindManyAsync(ids, source.Token);

        result.Value.ShouldBeSameAs(values);
        await requester.Received(1).SendAsync(Arg.Any<IRequest<IReadOnlyList<int>>>(), cancellationToken: source.Token);
        ((ICustom)sut).Provider.ShouldBeSameAs(requester);
    }

    /// <summary>Exposes the inherited requester through a second contract.</summary>
    /// <example><code>ICustom contract = lookup;</code></example>
    public interface ICustom : IModuleContract
    {
        /// <summary>Gets the requester used by the provider.</summary>
        /// <example><code>var requester = contract.Provider;</code></example>
        IRequester Provider { get; }
    }

    /// <summary>Looks up one string key.</summary>
    /// <example><code>var query = new One("a");</code></example>
    public sealed class One(string id) : RequestBase<int>
    {
        /// <summary>Gets the requested key.</summary>
        /// <example><code>var id = query.Id;</code></example>
        public string Id { get; } = id;
    }

    /// <summary>Carries the exact input collection.</summary>
    /// <example><code>var query = new Many(["a", "a"]);</code></example>
    public sealed class Many(IReadOnlyCollection<string> ids) : RequestBase<IReadOnlyList<int>>
    {
        /// <summary>Gets the keys in caller order.</summary>
        /// <example><code>var ids = query.Ids;</code></example>
        public IReadOnlyCollection<string> Ids { get; } = ids;
    }

    /// <summary>Binds the lookup helper to the two provider queries.</summary>
    /// <example><code>var lookup = new Lookup(requester, id => new One(id));</code></example>
    public sealed class Lookup(IRequester requester, Func<string, IRequest<int>> find)
        : LookupContractBase<string, int>(requester, find, ids => new Many(ids)), ICustom
    {
        /// <inheritdoc/>
        public IRequester Provider => this.Requester;
    }
}
