// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license
namespace BridgingIT.DevKit.Examples.DoFiesta.Application.Modules.Core;

using BridgingIT.DevKit.Application.Identity;
using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Domain.Model;
using BridgingIT.DevKit.Domain.Repositories;
using BridgingIT.DevKit.Examples.DoFiesta.Domain.Model;
using BridgingIT.DevKit.Examples.DoFiesta.Domain.Modules.Core;
using FluentValidation;

/// <summary>Creates a todo item using validated input and the shared assignee email value object.</summary>
/// <example><code>var command = new TodoItemCreateCommand { Model = model };</code></example>
[Command]
[HandlerRetry(2, 300)]
[HandlerTimeout(5000)]
public partial class TodoItemCreateCommand
{
    [ValidateNotNull]
    public TodoItemModel Model { get; set; }

    [Validate]
    private static void Validate(InlineValidator<TodoItemCreateCommand> validator)
    {
        validator.RuleFor(c => c.Model.Id).MustBeDefaultOrEmptyGuid();
        validator.RuleFor(c => c.Model.Title).NotNull().NotEmpty();
        validator.RuleFor(c => c.Model.Assignee)
            .Must(value => string.IsNullOrWhiteSpace(value) || EmailAddress.Create(value).IsSuccess)
            .WithMessage("Enter a valid assignee email address.");
    }

    [Handle]
    private async Task<Result<TodoItemModel>> HandleAsync(
        IMapper mapper,
        IGenericRepository<TodoItem> repository,
        IEntityPermissionProvider permissionProvider,
        ISequenceNumberGenerator numberGenerator,
        ICurrentUserAccessor currentUserAccessor,
        IRepositoryTransaction<TodoItem> transaction,
        IAuditContext audit,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(this.Model.Assignee) && !string.IsNullOrWhiteSpace(currentUserAccessor.Email))
        {
            this.Model.Assignee = currentUserAccessor.Email;
        }

        return await Result<TodoItem>.Success(mapper.Map<TodoItemModel, TodoItem>(this.Model))

                // Start transaction scope using repository transaction
                .StartOperation(transaction.BeginAsync)
                    // Set current user
                    .Tap(e => e.UserId = currentUserAccessor.UserId)
                    // Generate sequence number
                    .TapAsync(async (e, ct) =>
                    {
                        var seqResult = await numberGenerator.GetNextAsync("TodoItemSequence", "core", cancellationToken: ct);
                        e.Number = seqResult.IsSuccess ? (int)seqResult.Value : 0;
                    }, cancellationToken: cancellationToken)
                    // Check business rules
                    .UnlessAsync(async (e, ct) => await Rule
                        .Add(RuleSet.IsNotEmpty(e.Title))
                        .Add(RuleSet.NotEqual(e.Title, "todo"))
                        .Add(new TitleShouldBeUniqueRule(e.Title, repository))
                        .CheckAsync(ct), cancellationToken: cancellationToken)
                    // Register domain event
                    .Tap(e => e.DomainEvents.Register(new TodoItemCreatedDomainEvent(e)))
                    .Tap(e => e.DomainEvents.Register(new EntityCreatedDomainEvent<TodoItem>(e)))
                    // Insert into database
                    .BindAsync(async (e, ct) =>
                        await repository.InsertResultAsync(e, ct), cancellationToken: cancellationToken)
                    // Set permissions
                    .Tap(e =>
                        new EntityPermissionProviderBuilder(permissionProvider)
                            .ForUser(e.UserId)
                                .WithPermission<TodoItem>(e.Id, Permission.Read)
                                .WithPermission<TodoItem>(e.Id, Permission.Write)
                                .WithPermission<TodoItem>(e.Id, Permission.Delete)
                            .Build())
                    // Add business identity without retaining free-form titles or contact details.
                    .Tap(e =>
                    {
                        audit.Current?.AddResource<TodoItem>(e.Id);
                        audit.Current?.SetDetail("todo.number", AuditValue.From(e.Number));
                    })

                // End transaction (commit on success, rollback on failure)
                .EndOperationAsync(cancellationToken: cancellationToken)

                // Map entity back to model
                .Map(mapper.Map<TodoItem, TodoItemModel>);
    }
}
