namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Shares a single provider read per logical key and bounds retained successes by count, age and size.</summary>
/// <example><code>services.AddSecrets(s => s.WithFiles(directory).WithCache(c => c.WithLimits(100, 1048576)));</code></example>
public sealed class SecretCache(SecretRuntime runtime, TimeProvider clock, SecretTelemetry telemetry, IHostApplicationLifetime lifetime = null)
{
    private readonly Lock sync = new();
    private readonly Dictionary<string, Entry> values = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, TaskCompletionSource<Result<SecretRecord>>> reads = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Observation> observations = new(StringComparer.OrdinalIgnoreCase);
    private long size;

    internal Task<Result<SecretRecord>> GetOrLoadAsync(string name, bool refresh, CancellationToken token)
    {
        TaskCompletionSource<Result<SecretRecord>> reader;
        lock (this.sync)
        {
            if (this.values.TryGetValue(name, out var item))
            {
                if (item.Deadline <= clock.GetUtcNow())
                {
                    this.Evict(name);
                }
                else if (!refresh)
                {
                    telemetry.RecordOperation("cache", "hit");
                    return Task.FromResult(Result<SecretRecord>.Success(item.Value));
                }
            }

            if (this.reads.TryGetValue(name, out reader))
            {
                telemetry.RecordOperation("cache", "shared");
                return reader.Task.WaitAsync(token);
            }

            reader = new(TaskCreationOptions.RunContinuationsAsynchronously);
            this.reads.Add(name, reader);
        }

        telemetry.RecordOperation("cache", refresh ? "refresh" : "miss");
        _ = this.LoadAsync(name, reader);
        return reader.Task.WaitAsync(token);
    }

    internal void Invalidate(string name)
    {
        lock (this.sync)
        {
            this.Evict(name);
            this.reads.Remove(name);
        }
    }

    internal int InvalidateAll()
    {
        lock (this.sync)
        {
            var count = this.values.Count;
            this.values.Clear();
            this.reads.Clear();
            this.size = 0;
            return count;
        }
    }

    internal IReadOnlyList<SecretKeyStatus> Snapshot()
    {
        lock (this.sync)
        {
            var now = clock.GetUtcNow();
            return this.observations.Select(pair =>
            {
                var cached = this.values.TryGetValue(pair.Key, out var item) && item.Deadline > now;
                return new SecretKeyStatus(pair.Key, cached, cached ? item.Deadline - now : null,
                    pair.Value.When, pair.Value.Outcome, [], cached ? now - item.Loaded : null);
            }).ToArray();
        }
    }

    private async Task LoadAsync(string name, TaskCompletionSource<Result<SecretRecord>> reader)
    {
        var token = lifetime?.ApplicationStopping ?? CancellationToken.None;
        try
        {
            var started = clock.GetTimestamp();
            var loaded = clock.GetUtcNow();
            var result = await runtime.RunAsync(store => store.ReadAsync(name, token), token);
            var now = clock.GetUtcNow();
            if (result.IsSuccess)
            {
                var value = result.Value;
                var reason = SecretProvider.CheckValue(name, value, now);
                if (reason != null)
                {
                    result = SecretFailure.Of<SecretRecord>(reason);
                }
            }

            var outcome = SecretFailure.Code(result);
            lock (this.sync)
            {
                // A reader object is its own generation. Eviction or clear detaches that generation,
                // so late completions can finish callers without overwriting newer values or observations.
                if (this.reads.TryGetValue(name, out var active) && active == reader)
                {
                    this.reads.Remove(name);
                    if (result.IsSuccess)
                    {
                        this.Retain(name, result.Value, loaded, now);
                    }
                    else if (outcome is "SecretMissing" or "SecretDeleted" or "SecretDisabled" or "SecretExpired")
                    {
                        this.Evict(name);
                    }

                    if (this.observations.Count >= runtime.Cache.MaxEntries && !this.observations.ContainsKey(name))
                    {
                        this.observations.Remove(this.observations.Keys.First());
                    }

                    this.observations[name] = new(now, outcome);
                }
            }

            telemetry.RecordOperation("read", outcome, started: started);
            reader.TrySetResult(result);
        }
        catch (Exception)
        {
            lock (this.sync)
            {
                if (this.reads.TryGetValue(name, out var active) && active == reader)
                {
                    this.reads.Remove(name);
                }
            }

            if (token.IsCancellationRequested)
            {
                reader.TrySetCanceled(token);
            }
            else
            {
                reader.TrySetResult(SecretFailure.Of<SecretRecord>("SecretUnavailable"));
            }
        }
    }

    private void Retain(string name, SecretRecord value, DateTimeOffset loaded, DateTimeOffset now)
    {
        this.Evict(name);
        var options = runtime.Cache;
        if (!options.Enabled || value.GetSize() > options.MaxBytes)
        {
            return;
        }

        var deadline = loaded + options.Lifetime;
        if (value.Info.ExpiresAt is { } expires && expires < deadline)
        {
            deadline = expires;
        }

        if (deadline <= now)
        {
            return;
        }

        while (this.values.Count >= options.MaxEntries || this.size + value.GetSize() > options.MaxBytes)
        {
            this.Evict(this.values.Keys.First());
        }

        this.values.Add(name, new(value, loaded, deadline));
        this.size += value.GetSize();
    }

    private void Evict(string name)
    {
        if (this.values.Remove(name, out var old))
        {
            this.size -= old.Value.GetSize();
        }
    }

    private sealed record Entry(SecretRecord Value, DateTimeOffset Loaded, DateTimeOffset Deadline);

    private sealed record Observation(DateTimeOffset When, string Outcome);
}
