// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.Domain;

using System.Text.Json;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Qualifies smart-enum ID resolution when building filter specifications.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~SmartEnumerationFilterTests</code></example>
public class SmartEnumerationFilterTests
{
    /// <summary>Resolves integral IDs and preserves each type's existing string conversion.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Build_RecognizedStatusId_MatchesByIdentity</code></example>
    [Theory]
    [InlineData(2)]
    [InlineData(2L)]
    [InlineData("2")]
    [InlineData("Pending")]
    public void Build_RecognizedStatusId_MatchesByIdentity(object value)
    {
        var criterion = new FilterCriteria(nameof(Ticket.Status), FilterOperator.Equal, value);

        var sut = SpecificationBuilder.Build<Ticket>([criterion]).Single();

        sut.IsSatisfiedBy(new Ticket { Status = new TicketStatus(2, "Same ID") }).ShouldBeTrue();
        sut.IsSatisfiedBy(new Ticket { Status = TicketStatus.New }).ShouldBeFalse();
    }

    /// <summary>Rejects unknown or malformed IDs with the field and enumeration type in the error.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Build_InvalidStatusId_ReportsFieldAndType</code></example>
    [Theory]
    [InlineData(99)]
    [InlineData(2.5)]
    [InlineData("missing")]
    public void Build_InvalidStatusId_ReportsFieldAndType(object value)
    {
        var criterion = new FilterCriteria(nameof(Ticket.Status), FilterOperator.Equal, value);

        var error = Should.Throw<ArgumentException>(() => SpecificationBuilder.Build<Ticket>([criterion]));

        error.Message.ShouldContain(nameof(Ticket.Status));
        error.Message.ShouldContain(nameof(TicketStatus));
    }

    /// <summary>Reads scalar JSON IDs and compares generic enumeration instances by value.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Build_JsonIds_MatchIntegerAndGuidEnumerations</code></example>
    [Fact]
    public void Build_JsonIds_MatchIntegerAndGuidEnumerations()
    {
        using var number = JsonDocument.Parse("2");
        using var queue = JsonDocument.Parse(JsonSerializer.Serialize(TicketQueue.Fast.Id));
        var filter = new FilterModel
        {
            Filters = [new(nameof(Ticket.Status), FilterOperator.Equal, number.RootElement),
                new(nameof(Ticket.Queue), FilterOperator.NotEqual, queue.RootElement)]
        };

        var sut = SpecificationBuilder.Build<Ticket>(filter).ToArray();

        sut.ShouldAllBe(s => s.IsSatisfiedBy(new Ticket { Status = TicketStatus.Pending, Queue = TicketQueue.Standard }));
        sut.Last().IsSatisfiedBy(new Ticket { Queue = new TicketQueue(TicketQueue.Fast.Id, "Same ID") }).ShouldBeFalse();
    }

    /// <summary>Resolves IDs inside collection predicates and accepts null as an equality target.</summary>
    /// <example><code>dotnet test --filter FullyQualifiedName~Build_ChildAndNullFilters_MatchStoredValues</code></example>
    [Fact]
    public void Build_ChildAndNullFilters_MatchStoredValues()
    {
        using var jsonNull = JsonDocument.Parse("null");
        var status = new FilterCriteria(nameof(Ticket.Status), FilterOperator.Equal, 2);
        var any = new FilterCriteria(nameof(Ticket.Related), FilterOperator.Any, status);
        var unset = new FilterCriteria(nameof(Ticket.Status), FilterOperator.Equal, jsonNull.RootElement);

        var child = SpecificationBuilder.Build<Ticket>([any]).Single();
        var nullStatus = SpecificationBuilder.Build<Ticket>([unset]).Single();

        child.IsSatisfiedBy(new Ticket { Related = [new() { Status = TicketStatus.Pending }] }).ShouldBeTrue();
        child.IsSatisfiedBy(new Ticket { Related = [new() { Status = TicketStatus.New }] }).ShouldBeFalse();
        nullStatus.IsSatisfiedBy(new Ticket()).ShouldBeTrue();
        nullStatus.IsSatisfiedBy(new Ticket { Status = TicketStatus.New }).ShouldBeFalse();
    }

    private sealed class Ticket : Entity<Guid>
    {
        public TicketStatus Status { get; set; }

        public TicketQueue Queue { get; set; }

        public List<Ticket> Related { get; set; } = [];
    }

    private sealed class TicketStatus(int id, string value) : Enumeration(id, value)
    {
        public static readonly TicketStatus New = new(1, "New");
        public static readonly TicketStatus Pending = new(2, "Pending");

        public static implicit operator TicketStatus(string value) => GetAll<TicketStatus>().FirstOrDefault(s => s.Value == value);
    }

    private sealed class TicketQueue(Guid id, string value) : Enumeration<Guid, string>(id, value)
    {
        public static readonly TicketQueue Standard = new(Guid.Parse("9eca802d-20e1-4d58-a48d-aa861d511897"), "Standard");
        public static readonly TicketQueue Fast = new(Guid.Parse("3d673d4f-1666-456a-bea7-6ed0b5544a8f"), "Fast");
    }
}
