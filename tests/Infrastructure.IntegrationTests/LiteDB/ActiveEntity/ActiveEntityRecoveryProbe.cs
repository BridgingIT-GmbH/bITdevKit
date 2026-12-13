// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.ActiveEntity;

using BridgingIT.DevKit.Common;
using BridgingIT.DevKit.Domain;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Stages a fixture write in an independent process for file recovery checks.</summary>
/// <example><code>dotnet BridgingIT.DevKit.Infrastructure.IntegrationTests.dll --activeentity-recovery-probe recovery.db commit</code></example>
public static class ActiveEntityRecoveryProbe
{
    /// <summary>Stages one record and signals the test after a confirmed commit or before a forced shutdown.</summary>
    /// <example><code>dotnet BridgingIT.DevKit.Infrastructure.IntegrationTests.dll --activeentity-recovery-probe recovery.db interrupt</code></example>
    public static async Task<int> Main(string[] args)
    {
        if (args is not ["--activeentity-recovery-probe", var file, var mode] || mode is not ("commit" or "interrupt"))
        {
            return 2;
        }

        await using var services = CreateServices(file);
        await using var scope = services.CreateAsyncScope();
        var provider = scope.ServiceProvider.GetRequiredService<IActiveEntityEntityProvider<RecoveryEntry, Guid>>();
        var transaction = await provider.BeginTransactionAsync();
        if (transaction.IsFailure)
        {
            return 3;
        }

        var entry = new RecoveryEntry { Id = Guid.NewGuid(), Label = mode };
        var domainEvent = new RecoveryEvent { Label = entry.Label };
        entry.RegisterDomainEvent(domainEvent, false);
        var inserted = await provider.InsertAsync(entry);
        if (inserted.IsFailure)
        {
            return 4;
        }

        if (mode == "commit" && (await provider.CommitTransactionAsync()).IsFailure)
        {
            return 5;
        }

        Console.WriteLine($"ready {entry.Id:D} {domainEvent.EventId:D}");
        Console.Out.Flush();
        if (mode == "interrupt")
        {
            await Task.Delay(Timeout.InfiniteTimeSpan);
        }

        return 0;
    }

    /// <summary>Opens a disposable database with atomic domain-event and history capture.</summary>
    /// <example><code>await using var services = ActiveEntityRecoveryProbe.CreateServices(file);</code></example>
    public static ServiceProvider CreateServices(string file)
    {
        global::LiteDB.LiteDBPragmas.I_AM_AWARE_MY_DATABASE_BREAKS_WHEN_I_USE_THIS();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLiteDbDatabase(options => options.ConnectionString = file);
        services.AddActiveEntity(configuration => configuration.For<RecoveryEntry, Guid>()
            .UseLiteDbProvider(options => options.CollectionName = "recovery_entries"));
        services.AddLiteDbDomainEventOutbox();
        services.AddLiteDbChangeHistory(options => options.Track<RecoveryEntry>()
            .CaptureChanges().AllowRestore(entry => entry.Label).UseValidatedSetter());
        return services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true });
    }

    /// <summary>Represents one committed or interrupted fixture mutation.</summary>
    /// <example><code>var entry = new RecoveryEntry { Id = Guid.NewGuid(), Label = "committed" };</code></example>
    public sealed class RecoveryEntry : ActiveEntity<RecoveryEntry, Guid>
    {
        /// <summary>Gets or sets the fixture label used to verify durable state.</summary>
        /// <example><code>entry.Label = "committed";</code></example>
        public string Label { get; set; }
    }

    /// <summary>Records the event coupled with the fixture mutation.</summary>
    /// <example><code>var domainEvent = new RecoveryEvent { Label = entry.Label };</code></example>
    public sealed class RecoveryEvent : DomainEventBase
    {
        /// <summary>Gets or sets the fixture label serialized into the outbox.</summary>
        /// <example><code>domainEvent.Label = "committed";</code></example>
        public string Label { get; set; }
    }
}
