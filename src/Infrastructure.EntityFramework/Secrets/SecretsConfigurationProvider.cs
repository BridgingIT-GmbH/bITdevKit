// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Collections.Immutable;
using Microsoft.Extensions.Configuration;

/// <summary>Publishes a case-insensitive, read-only snapshot of current EF text secrets.</summary>
/// <example><code>ef.WithConfigurationProvider(p => p.WithPrefix("Shipping--"));</code></example>
public sealed class SecretsConfigurationProvider : ConfigurationProvider, IConfigurationSource, ISecretsConfigurationProvider, IDisposable
{
    private readonly Lock sync = new();
    private readonly SortedDictionary<DateTimeOffset, HashSet<string>> deadlines = [];
    private volatile ImmutableDictionary<string, ImmutableList<Entry>> snapshot =
        ImmutableDictionary.Create<string, ImmutableList<Entry>>(StringComparer.OrdinalIgnoreCase);
    private volatile Func<bool> available;
    private Func<Task> reload;
    private Action notify;
    private TimeProvider clock;
    private ITimer timer;

    /// <summary>Attaches the empty source without resolving any services.</summary>
    /// <example><code>configurationBuilder.Add(new SecretsConfigurationProvider());</code></example>
    public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

    /// <summary>Reloads from the built host only after its initial publication.</summary>
    /// <example><code>configurationRoot.Reload();</code></example>
    public override void Load()
    {
        if (this.available?.Invoke() == true && this.reload is { } refresh)
        {
            // IConfigurationRoot.Reload is synchronous and raises its own change token when Load returns.
            Task.Run(refresh).GetAwaiter().GetResult();
        }
    }

    /// <summary>Reads one unambiguous, unexpired value without contacting the store.</summary>
    /// <example><code>var present = provider.TryGet("Shipping:Key", out var value);</code></example>
    public override bool TryGet(string key, out string value)
    {
        value = null;
        if (this.available?.Invoke() != true || !this.snapshot.TryGetValue(key, out var entries))
        {
            return false;
        }

        var now = this.clock.GetUtcNow();
        foreach (var entry in entries)
        {
            if (entry.ExpiresAt <= now)
            {
                continue;
            }

            if (value is not null)
            {
                value = null;
                return false;
            }

            value = entry.Text;
        }

        return value is not null;
    }

    /// <summary>Enumerates visible children for section binding without issuing SQL.</summary>
    /// <example><code>var children = provider.GetChildKeys([], "Shipping");</code></example>
    public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string parentPath)
    {
        var prefix = parentPath is null ? string.Empty : parentPath + ConfigurationPath.KeyDelimiter;
        return earlierKeys.Concat(this.snapshot.Keys
            .Where(key => key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) && this.TryGet(key, out _))
            .Select(key => key[prefix.Length..].Split(':', 2)[0]))
            .OrderBy(key => key, ConfigurationKeyComparer.Instance);
    }

    /// <summary>Ignores configuration writes. Only authorized secret operations can change stored values.</summary>
    /// <example><code>configuration["Shipping:Key"] = "local";</code></example>
    public override void Set(string key, string value)
    {
    }

    /// <summary>Stops expiration notifications and releases the host callbacks and values.</summary>
    /// <example><code>provider.Dispose();</code></example>
    public void Dispose()
    {
        lock (this.sync)
        {
            this.available = null;
            this.reload = null;
            this.notify = null;
            this.timer?.Dispose();
            this.timer = null;
            this.snapshot = this.snapshot.Clear();
            this.deadlines.Clear();
        }
    }

    internal void Attach(TimeProvider clock, Func<bool> available, Func<Task> reload, Action notify)
    {
        lock (this.sync)
        {
            this.clock = clock;
            this.timer = clock.CreateTimer(_ => this.Expire(), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
            this.reload = reload;
            this.notify = notify;
            this.available = available;
        }
    }

    internal void Publish(string path, IEnumerable<(string Path, string Text, DateTimeOffset? ExpiresAt)> values)
    {
        lock (this.sync)
        {
            var next = path is null ? this.snapshot.Clear().ToBuilder() : this.snapshot.Remove(path).ToBuilder();
            if (path is null)
            {
                this.deadlines.Clear();
            }
            else if (this.snapshot.TryGetValue(path, out var previous))
            {
                foreach (var entry in previous)
                {
                    if (entry.ExpiresAt is { } deadline && this.deadlines.TryGetValue(deadline, out var paths))
                    {
                        paths.Remove(path);
                        if (paths.Count == 0)
                        {
                            this.deadlines.Remove(deadline);
                        }
                    }
                }
            }

            foreach (var item in values)
            {
                var entries = next.TryGetValue(item.Path, out var existing) ? existing : ImmutableList<Entry>.Empty;
                next[item.Path] = entries.Add(new Entry(item.Text, item.ExpiresAt));
                if (item.ExpiresAt is { } deadline)
                {
                    if (!this.deadlines.TryGetValue(deadline, out var paths))
                    {
                        paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        this.deadlines.Add(deadline, paths);
                    }

                    paths.Add(item.Path);
                }
            }

            this.snapshot = next.ToImmutable();
            this.ScheduleExpiration();
        }
    }

    internal void Notify() => this.OnReload();

    private void Expire()
    {
        lock (this.sync)
        {
            if (this.timer is null)
            {
                return;
            }

            var now = this.clock.GetUtcNow();
            var next = this.snapshot.ToBuilder();
            // A timer tick touches just the due paths, including any aliases at those paths.
            while (this.deadlines.Count != 0 && this.deadlines.First().Key <= now)
            {
                var (deadline, paths) = this.deadlines.First();
                this.deadlines.Remove(deadline);
                foreach (var path in paths)
                {
                    if (!next.TryGetValue(path, out var entries))
                    {
                        continue;
                    }

                    var live = entries.RemoveAll(entry => entry.ExpiresAt <= now);
                    if (live.IsEmpty)
                    {
                        next.Remove(path);
                    }
                    else
                    {
                        next[path] = live;
                    }
                }
            }

            this.ScheduleExpiration();
            var updated = next.ToImmutable();
            if (ReferenceEquals(updated, this.snapshot))
            {
                return;
            }

            this.snapshot = updated;
        }

        this.notify?.Invoke();
    }

    private void ScheduleExpiration()
    {
        var delay = this.deadlines.Count == 0 ? Timeout.InfiniteTimeSpan
            : TimeSpan.FromMilliseconds(Math.Clamp((this.deadlines.First().Key - this.clock.GetUtcNow()).TotalMilliseconds, 1, int.MaxValue));
        this.timer?.Change(delay, Timeout.InfiniteTimeSpan);
    }

    private sealed class Entry(string text, DateTimeOffset? expiresAt)
    {
        public readonly string Text = text;
        public readonly DateTimeOffset? ExpiresAt = expiresAt;
    }
}
