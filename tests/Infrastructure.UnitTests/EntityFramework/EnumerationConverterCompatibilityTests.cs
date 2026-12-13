// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Infrastructure.UnitTests.EntityFramework;

using BridgingIT.DevKit.Infrastructure.EntityFramework;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

/// <summary>Checks compatibility with scalar rows written before converter changes.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~EnumerationConverterCompatibilityTests</code></example>
public class EnumerationConverterCompatibilityTests
{
    /// <summary>Loads raw SQLite columns and round-trips the three converter arities.</summary>
    /// <example><code>await suite.Converters_ReadAndWriteExistingProviderValues();</code></example>
    [Fact]
    public async Task Converters_ReadAndWriteExistingProviderValues()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var options = new DbContextOptionsBuilder<ConversionContext>().UseSqlite(connection).Options;

        await using (var context = new ConversionContext(options))
        {
            await context.Database.EnsureCreatedAsync();
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO ConversionRows (Id, Status, Category, Lane) VALUES (1, 1, 1, {Lane.First.Id})");
        }

        await using (var context = new ConversionContext(options))
        {
            var sut = await context.Set<ConversionRow>().SingleAsync();
            sut.Status.ShouldBeSameAs(Status.First);
            sut.Category.ShouldBeSameAs(Category.First);
            sut.Lane.ShouldBeSameAs(Lane.First);
            sut.Status = Status.Second;
            sut.Category = Category.Second;
            sut.Lane = Lane.Second;
            await context.SaveChangesAsync();
        }

        await using (var context = new ConversionContext(options))
        {
            var sut = await context.Set<ConversionRow>().SingleAsync();
            sut.Status.ShouldBeSameAs(Status.Second);
            sut.Category.ShouldBeSameAs(Category.Second);
            sut.Lane.ShouldBeSameAs(Lane.Second);
        }

        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT Status, Category, Lane FROM ConversionRows";
        await using var reader = await command.ExecuteReaderAsync();
        (await reader.ReadAsync()).ShouldBeTrue();
        reader.GetInt64(0).ShouldBe(2L);
        reader.GetInt64(1).ShouldBe(2L);
        reader.GetGuid(2).ShouldBe(Lane.Second.Id);
    }

    private sealed record Payload(string Name);

    private sealed class Status(int id, string value) : Enumeration(id, value)
    {
        public static readonly Status First = new(1, "First");
        public static readonly Status Second = new(2, "Second");
    }

    private sealed class Category(int id, Payload value) : Enumeration<Payload>(id, value)
    {
        public static readonly Category First = new(1, new("First"));
        public static readonly Category Second = new(2, new("Second"));
    }

    private sealed class Lane(Guid id, Payload value) : Enumeration<Guid, Payload>(id, value)
    {
        public static readonly Lane First = new(new Guid("49892de3-3693-4f4d-b92b-f1e65edf63a9"), new("First"));
        public static readonly Lane Second = new(new Guid("144a5c96-7bd2-4c1d-9179-5470eda4ca33"), new("Second"));
    }

    private sealed class ConversionRow
    {
        public int Id { get; set; }
        public Status Status { get; set; }
        public Category Category { get; set; }
        public Lane Lane { get; set; }
    }

    private sealed class ConversionContext(DbContextOptions<ConversionContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder builder)
        {
            var row = builder.Entity<ConversionRow>().ToTable("ConversionRows");
            row.Property(entity => entity.Status).HasConversion(new EnumerationConverter<Status>());
            row.Property(entity => entity.Category).HasConversion(new EnumerationConverter<Payload, Category>());
            row.Property(entity => entity.Lane).HasConversion(new EnumerationConverter<Guid, Payload, Lane>());
        }
    }
}
