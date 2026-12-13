// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Registers the actual aggregation owners once and exposes detached registrations.</summary>
/// <example><code>using var registration = registry.Register(source);</code></example>
public sealed class MetricsStorageSourceRegistry
{
    private readonly object gate = new();
    private readonly Dictionary<string, IMetricsStorageSource> sources = new(StringComparer.Ordinal);

    /// <summary>Registers an owner until the returned lease is disposed.</summary>
    /// <example><code>var registration = registry.Register(source);</code></example>
    public IDisposable Register(IMetricsStorageSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        lock (this.gate)
        {
            if (this.sources.TryGetValue(source.SourceKey, out var existing))
            {
                if (!ReferenceEquals(existing, source)) throw new InvalidOperationException("Duplicate metrics storage source.");
                return new Registration(() => { });
            }

            this.sources.Add(source.SourceKey, source);
        }

        return new Registration(() => { lock (this.gate) if (this.sources.GetValueOrDefault(source.SourceKey) == source) this.sources.Remove(source.SourceKey); });
    }

    /// <summary>Returns the current owners without retaining a registry lock.</summary>
    /// <example><code>var owners = registry.Snapshot();</code></example>
    public IReadOnlyList<IMetricsStorageSource> Snapshot() { lock (this.gate) return this.sources.Values.ToArray(); }

    private sealed class Registration(Action release) : IDisposable
    {
        private Action callback = release;
        public void Dispose() => Interlocked.Exchange(ref this.callback, null)?.Invoke();
    }
}

/// <summary>Defers resolving an existing singleton until background startup.</summary>
/// <param name="SourceKey">The expected source identity.</param>
/// <param name="Factory">The existing singleton factory.</param>
/// <example><code>services.AddSingleton(new MetricsStorageSourceRegistration(key, Resolve));</code></example>
public sealed record MetricsStorageSourceRegistration(string SourceKey, Func<IServiceProvider, IMetricsStorageSource> Factory);
