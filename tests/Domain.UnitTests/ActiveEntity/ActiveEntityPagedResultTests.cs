// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.ActiveEntity;

using System.Linq.Expressions;
using BridgingIT.DevKit.Domain.Repositories;

/// <summary>Verifies ActiveEntity pagination at the provider boundary.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~ActiveEntityPagedResultTests</code></example>
public class ActiveEntityPagedResultTests
{
    /// <summary>Rejects an overflowing fluent page before resolving provider reads or hooks.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FluentFilterModel_Overflow</code></example>
    [Theory]
    [InlineData(0)]
    [InlineData(10)]
    public async Task FluentFilterModel_Overflow_FailsBeforeProviderAndBehaviors(int pageSize)
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<QueryLedgerEntry, int>>();
        var behavior = Substitute.For<IActiveEntityBehavior<QueryLedgerEntry>>();
        var ctx = new ActiveEntityContext<QueryLedgerEntry, int>(provider, [behavior]);
        var sut = QueryLedgerEntry.Query(ctx).Apply(new FilterModel { Page = int.MaxValue, PageSize = pageSize });

        IResult[] results = [await sut.ToPagedListAsync(), await sut.ToPagedIdsAsync(), await sut.ProjectAllPagedAsync(e => e.Id)];
        foreach (var result in results)
        {
            result.IsFailure.ShouldBeTrue();
            result.Errors.OfType<ExceptionError>().Single().Exception.ShouldBeOfType<OverflowException>();
        }

        provider.ReceivedCalls().ShouldBeEmpty();
        behavior.ReceivedCalls().ShouldBeEmpty();
    }

    /// <summary>Checks model page defaults, explicit overrides and the selected context's cancellation token.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~FluentFilterModel_Ids_UseWindowAndCancellation</code></example>
    [Fact]
    public async Task FluentFilterModel_Ids_UseWindowAndCancellation()
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<QueryLedgerEntry, int>>();
        var behavior = Substitute.For<IActiveEntityBehavior<QueryLedgerEntry>>();
        using var cancellation = new CancellationTokenSource();
        var ct = cancellation.Token;
        behavior.BeforeFindAllIdsAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Any<IFindOptions<QueryLedgerEntry>>(), ct).Returns(Result.Success());
        behavior.BeforeFindAllIdsPagedAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Any<IFindOptions<QueryLedgerEntry>>(), ct).Returns(Result.Success());
        provider.FindAllIdsAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Any<IFindOptions<QueryLedgerEntry>>(), ct).Returns(Result<IEnumerable<int>>.Success([]));
        provider.FindAllIdsPagedAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Any<IFindOptions<QueryLedgerEntry>>(), ct).Returns(ResultPaged<int>.Success([]));
        var ctx = new ActiveEntityContext<QueryLedgerEntry, int>(provider, [behavior]);
        var filter = new FilterModel { Page = 2, PageSize = 0 };
        var sut = QueryLedgerEntry.Query(ctx).Skip(1).Take(1).Apply(filter);
        filter.Page = 7;

        await sut.ToIdsAsync(ct);
        await sut.ToPagedIdsAsync(ct);
        await sut.Take(2).ToPagedIdsAsync(ct);

        await provider.Received(1).FindAllIdsAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Is<IFindOptions<QueryLedgerEntry>>(o => o.Skip == null && o.Take == null), ct);
        await provider.Received(1).FindAllIdsPagedAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Is<IFindOptions<QueryLedgerEntry>>(o => o.Skip == 10 && o.Take == 10), ct);
        await provider.Received(1).FindAllIdsPagedAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Is<IFindOptions<QueryLedgerEntry>>(o => o.Skip == 10 && o.Take == 2), ct);
        await behavior.Received(1).BeforeFindAllIdsAsync(Arg.Any<IEnumerable<ISpecification<QueryLedgerEntry>>>(),
            Arg.Any<IFindOptions<QueryLedgerEntry>>(), ct);
    }

    [Theory]
    [InlineData(int.MaxValue, 10)]
    [InlineData(int.MaxValue, 0)]
    public async Task FilterPagedQueries_WithAnOverflowingOffset_ReturnFailureBeforeCallingTheProvider(int page, int pageSize)
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<PagedEntity, Guid>>();
        var behavior = Substitute.For<IActiveEntityBehavior<PagedEntity>>();
        var sut = new ActiveEntityContext<PagedEntity, Guid>(provider, [behavior]);
        var filter = new FilterModel { Page = page, PageSize = pageSize };

        var entities = await PagedEntity.FindAllPagedAsync(sut, filter);
        var ids = await PagedEntity.FindAllIdsPagedAsync(sut, filter);
        var projection = await PagedEntity.ProjectAllPagedAsync(sut, filter, entity => entity.Id);

        IResult[] results = [entities, ids, projection];
        foreach (var result in results)
        {
            result.IsFailure.ShouldBeTrue();
            result.Errors.OfType<ExceptionError>().Single().Exception.ShouldBeOfType<OverflowException>();
        }

        provider.ReceivedCalls().ShouldBeEmpty();
        behavior.ReceivedCalls().ShouldBeEmpty();
    }

    [Fact]
    public async Task FilterPagedQueries_WithAnOmittedPageSize_UseTheDefaultSizeAndRequestedPage()
    {
        var provider = Substitute.For<IActiveEntityEntityProvider<PagedEntity, Guid>>();
        var sut = new ActiveEntityContext<PagedEntity, Guid>(provider, []);
        var filter = new FilterModel { Page = 2, PageSize = 0 };

        await PagedEntity.FindAllPagedAsync(sut, filter);
        await PagedEntity.FindAllIdsPagedAsync(sut, filter);
        await PagedEntity.ProjectAllPagedAsync(sut, filter, entity => entity.Id);

        await provider.Received(1).FindAllPagedAsync(
            Arg.Any<IEnumerable<ISpecification<PagedEntity>>>(),
            Arg.Is<IFindOptions<PagedEntity>>(option => option.Skip == 10 && option.Take == 10));
        await provider.Received(1).FindAllIdsPagedAsync(
            Arg.Any<IEnumerable<ISpecification<PagedEntity>>>(),
            Arg.Is<IFindOptions<PagedEntity>>(option => option.Skip == 10 && option.Take == 10));
        await provider.Received(1).ProjectAllPagedAsync<Guid>(
            Arg.Any<IEnumerable<ISpecification<PagedEntity>>>(),
            Arg.Any<Expression<Func<PagedEntity, Guid>>>(),
            Arg.Is<IFindOptions<PagedEntity>>(option => option.Skip == 10 && option.Take == 10));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FindAllPagedAsync_WithBehaviorHooks_PreservesProviderPage(bool afterSucceeds)
    {
        var options = new FindOptions<PagedEntity> { Skip = 40, Take = 2 };
        var provider = Substitute.For<IActiveEntityEntityProvider<PagedEntity, Guid>>();
        provider.FindAllPagedAsync(Arg.Any<ISpecification<PagedEntity>>(), options)
            .Returns(ResultPaged<PagedEntity>.Success([], count: 39, page: 21, pageSize: 2).WithMessage("provider"));
        var behavior = Substitute.For<IActiveEntityBehavior<PagedEntity>>();
        behavior.BeforeFindAllPagedAsync(options).Returns(Result.Success("before"));
        behavior.AfterFindAllPagedAsync(options, Arg.Any<ResultPaged<PagedEntity>>(), true)
            .Returns(afterSucceeds ? Result.Success("after") : Result.Failure("after"));
        var context = new ActiveEntityContext<PagedEntity, Guid>(provider, [behavior]);

        var result = await PagedEntity.FindAllPagedAsync(context, entity => true, options);

        result.IsSuccess.ShouldBe(afterSucceeds);
        result.Value.ShouldBeEmpty();
        result.TotalCount.ShouldBe(39);
        result.CurrentPage.ShouldBe(21);
        result.PageSize.ShouldBe(2);
        result.Messages.ShouldBe(["before", "provider", "after"]);
        result.Errors.ShouldBeEmpty();
    }

    public sealed class PagedEntity : ActiveEntity<PagedEntity, Guid>;
}
