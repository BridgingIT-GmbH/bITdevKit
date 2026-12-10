// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain;

/// <summary>Associates a deletion policy with its provider for one asynchronous operation.</summary>
/// <example><code>using var scope = ActiveEntityDeletionScope.Enter(provider, policy);</code></example>
public static class ActiveEntityDeletionScope
{
    private static readonly AsyncLocal<Frame> Current = new();

    /// <summary>Gets the current policy for a provider, preserving isolation between providers and nested contexts.</summary>
    /// <example><code>var policy = ActiveEntityDeletionScope.GetPolicy(provider);</code></example>
    public static ActiveEntityDeletionPolicy GetPolicy(object provider)
    {
        for (var frame = Current.Value; frame is not null; frame = frame.Previous)
        {
            if (ReferenceEquals(frame.Provider, provider)) return frame.Policy;
        }

        return ActiveEntityDeletionPolicy.Unconfigured;
    }

    /// <summary>Enters a policy until the returned lease is disposed.</summary>
    /// <param name="provider">The provider whose operations use this policy.</param>
    /// <param name="policy">The immutable policy selected by the context.</param>
    /// <returns>A lease restoring the preceding frame on disposal.</returns>
    /// <example><code>using var scope = ActiveEntityDeletionScope.Enter(provider, policy);</code></example>
    public static IDisposable Enter(object provider, ActiveEntityDeletionPolicy policy)
    {
        ArgumentNullException.ThrowIfNull(provider);
        ArgumentNullException.ThrowIfNull(policy);
        var frame = new Frame(provider, policy, Current.Value);
        Current.Value = frame;
        return frame;
    }

    private sealed class Frame(object provider, ActiveEntityDeletionPolicy policy, Frame previous) : IDisposable
    {
        private bool disposed;

        public object Provider { get; } = provider;

        public ActiveEntityDeletionPolicy Policy { get; } = policy;

        public Frame Previous { get; } = previous;

        public void Dispose()
        {
            if (this.disposed) return;
            this.disposed = true;
            Current.Value = this.Previous;
        }
    }
}
