// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.IntegrationTests.LiteDB.Durable;

using BridgingIT.DevKit.Application.Messaging;
using BridgingIT.DevKit.Application.Queueing;
using BridgingIT.DevKit.Infrastructure.LiteDb;
using Microsoft.Extensions.DependencyInjection;

[IntegrationTest("Infrastructure")]
public class LiteDbDeliveryRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Pause_SubscriptionIdentifier_ShouldPreventDelivery(bool queueing)
    {
        await using var host = new LiteDbDurableTestHost(services =>
        {
            services.AddSingleton<MessageDeliveryRecorder>();
            services.AddSingleton<QueueDeliveryRecorder>();
            services.AddTransient<SuccessfulLedgerHandler>();
            services.AddTransient<DurableQueueHandler>();
            services.AddMessaging().WithLiteDbBroker(o => o.MessageExpiration = null);
            services.AddQueueing().WithLiteDbBroker(o => o.MessageExpiration = null);
        });
        if (queueing)
        {
            var sut = host.Services.GetRequiredService<LiteDbQueueBroker>();
            await sut.Subscribe<DurableQueueMessage, DurableQueueHandler>();
            await sut.Enqueue(new DurableQueueMessage { Timestamp = host.Clock.UtcNow });
            var subscription = (await sut.GetSubscriptionsAsync()).Single();
            await sut.PauseMessageTypeAsync(subscription.MessageType);
            await sut.ProcessPendingAsync();
            host.Services.GetRequiredService<QueueDeliveryRecorder>().Count.ShouldBe(0, subscription.MessageType);
            (await sut.GetSubscriptionsAsync()).Single().IsMessageTypePaused.ShouldBeTrue();
            await sut.ResumeMessageTypeAsync(subscription.MessageType);
            await sut.ProcessPendingAsync();
            host.Services.GetRequiredService<QueueDeliveryRecorder>().Count.ShouldBe(1);
        }
        else
        {
            var sut = host.Services.GetRequiredService<LiteDbMessageBroker>();
            await sut.Subscribe<DurableLedgerMessage, SuccessfulLedgerHandler>();
            await sut.Publish(new DurableLedgerMessage());
            var subscription = (await sut.GetSubscriptionsAsync()).Single();
            await sut.PauseMessageTypeAsync(subscription.MessageType);
            await sut.ProcessPendingAsync();
            host.Services.GetRequiredService<MessageDeliveryRecorder>().Successful.ShouldBe(0, subscription.MessageType);
            (await sut.GetSubscriptionsAsync()).Single().IsMessageTypePaused.ShouldBeTrue();
            await sut.ResumeMessageTypeAsync(subscription.MessageType);
            await sut.ProcessPendingAsync();
            host.Services.GetRequiredService<MessageDeliveryRecorder>().Successful.ShouldBe(1);
        }
    }

    [Fact]
    public void TypeResolution_UnknownOrAmbiguousNames_FailsInsteadOfPausingAnotherType()
    {
        Should.Throw<ArgumentException>(() => LiteDbMessageTypeResolver.Resolve("missing", [typeof(DurableLedgerMessage)]));
        Should.Throw<ArgumentException>(() => LiteDbMessageTypeResolver.Resolve("DuplicateMessage", [typeof(ReviewTypeScopeOne.DuplicateMessage), typeof(ReviewTypeScopeTwo.DuplicateMessage)]));
        LiteDbMessageTypeResolver.Resolve(typeof(DurableLedgerMessage).FullName, [typeof(DurableLedgerMessage)]).ShouldBe(typeof(DurableLedgerMessage).AssemblyQualifiedNameShort());
    }

}

public static class ReviewTypeScopeOne
{
    public class DuplicateMessage;
}

public static class ReviewTypeScopeTwo
{
    public class DuplicateMessage;
}
