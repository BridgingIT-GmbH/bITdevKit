namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;

/// <summary>Specifies admission rules and delivery guarantees for one registered message type.</summary>
/// <example><code>options.SafeSummary = message => message.PublicLabel;</code></example>
public sealed class NotificationTypeOptions<TMessage> where TMessage : class, INotificationMessage
{
    /// <summary>The selected content resolver type, or null to keep ordinary admission.</summary>
    /// <example><code>var resolverType = options.WithContentResolver&lt;PrintResolver&gt;().ContentResolverType;</code></example>
    public Type ContentResolverType { get; private set; }

    /// <summary>Selects a scoped content resolver for this message type.</summary>
    /// <example><code>options.WithContentResolver&lt;PrintResolver&gt;();</code></example>
    public NotificationTypeOptions<TMessage> WithContentResolver<TResolver>()
        where TResolver : class, INotificationContentStrategyResolver<TMessage>
    {
        this.ContentResolverType = typeof(TResolver);
        return this;
    }

    /// <summary>Checks provider settings at registration. A failure leaves this transport unavailable.</summary>
    /// <example><code>options.ValidateConfiguration = () => printSettings.Validate();</code></example>
    public Func<Result> ValidateConfiguration { get; set; }

    /// <summary>Applies channel defaults to a detached snapshot and validates it.</summary>
    /// <example><code>options.Prepare = (_, message) => Validate(message);</code></example>
    public Func<IServiceProvider, TMessage, Result> Prepare { get; set; }

    /// <summary>Returns a short label that operators are authorized to see.</summary>
    /// <example><code>options.SafeSummary = _ => "Reservation confirmation";</code></example>
    public Func<TMessage, string> SafeSummary { get; set; }

    /// <summary>Resolves the current provider identity that deduplicates sends by message ID.</summary>
    /// <remarks>Only supply this for a provider that guarantees deduplication within an unchanged scope.</remarks>
    /// <example><code>options.DeduplicationScope = services => services.GetRequiredService&lt;PrintSettings&gt;().QueueKey;</code></example>
    public Func<IServiceProvider, string> DeduplicationScope { get; set; }

    /// <summary>Moves binary parts out of a detached message before its fields are serialized.</summary>
    /// <remarks>Clear extracted bytes from the snapshot to keep them in the binary store only.</remarks>
    /// <example><code>options.ExtractBinaryParts = message => message.TakeDocuments();</code></example>
    public Func<TMessage, IReadOnlyList<byte[]>> ExtractBinaryParts { get; set; }

    /// <summary>Restores ordered binary parts after deserializing the claimed message.</summary>
    /// <example><code>options.RestoreBinaryParts = (message, parts) => message.RestoreDocuments(parts);</code></example>
    public Action<TMessage, IReadOnlyList<byte[]>> RestoreBinaryParts { get; set; }

    /// <summary>Overrides the shared transport attempt timeout for this adapter.</summary>
    /// <example><code>options.AttemptTimeout = TimeSpan.FromSeconds(15);</code></example>
    public TimeSpan? AttemptTimeout { get; set; }
}
