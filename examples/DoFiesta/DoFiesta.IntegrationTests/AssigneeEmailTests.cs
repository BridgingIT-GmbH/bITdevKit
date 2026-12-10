// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
namespace BridgingIT.DevKit.Examples.DoFiesta.IntegrationTests;

/// <summary>Verifies the shared email value object through the application's mapping and EF configuration.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~AssigneeEmailTests</code></example>
[Collection("DoFiesta")]
public sealed class AssigneeEmailTests(DoFiestaApplicationFactory factory)
{
    /// <summary>Normalizes an assignee through the real mapper and reloads the same validated value from SQL Server.</summary>
    /// <example><code>await suite.Assignee_SharedValueObject_RoundTripsMappingAndPersistence();</code></example>
    [Fact]
    public async Task Assignee_SharedValueObject_RoundTripsMappingAndPersistence()
    {
        var id = TodoItemId.Create(Guid.NewGuid());
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var mapper = scope.ServiceProvider.GetRequiredService<IMapper>();
            var email = mapper.Map<string, EmailAddress>(" Buyer@EXAMPLE.TEST ");
            email.Value.ShouldBe("Buyer@example.test");
            mapper.Map<EmailAddress, string>(email).ShouldBe("Buyer@example.test");
            mapper.Map<string, EmailAddress>(null).ShouldBeNull();
            var context = scope.ServiceProvider.GetRequiredService<CoreDbContext>();
            context.TodoItems.Add(new TodoItem
            {
                Id = id, Title = "Email round trip", UserId = factory.UserId,
                Status = TodoStatus.New, Priority = TodoPriority.Low, Assignee = email
            });
            await context.SaveChangesAsync();
        }

        await using var reading = factory.Services.CreateAsyncScope();
        var saved = await reading.ServiceProvider.GetRequiredService<CoreDbContext>().TodoItems.AsNoTracking().SingleAsync(item => item.Id == id);
        saved.Assignee.ShouldBeOfType<EmailAddress>();
        saved.Assignee.Value.ShouldBe("Buyer@example.test");
    }
}
