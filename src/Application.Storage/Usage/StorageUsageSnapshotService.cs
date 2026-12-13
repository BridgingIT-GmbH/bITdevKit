// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.Storage;

using Microsoft.Extensions.DependencyInjection;

/// <summary>Retains bounded, immutable, process-local observations independently of metrics export.</summary>
/// <example><code>var view = service.GetSnapshot(StorageUsageFeature.Documents);</code></example>
public sealed partial class StorageUsageSnapshotService(TimeProvider clock, IServiceProvider services) : IStorageUsageSnapshotService, IStorageUsageSnapshotWriter, IMetricsStorageSource
{
    private bool durableRead;
    private readonly object sync = new();
    private readonly Dictionary<(StorageUsageFeature Feature, string Store), MetricsResourceAuthority> authorities = [];
    private readonly Dictionary<(StorageUsageFeature Feature, string Store, string Scope), Dictionary<DateTimeOffset, MetricsResourceAuthority>> historyAuthorities = [];
    private readonly Dictionary<(StorageUsageFeature Feature, string Store), StorageUsageSnapshot> stores = [];
    private readonly Dictionary<(StorageUsageFeature Feature, string Store, string Scope), List<StorageUsageScopeSnapshot>> histories = [];
    private readonly Dictionary<(StorageUsageFeature Feature, string Store, string Scope), DateTimeOffset> observed = [];

    /// <inheritdoc />
    public IReadOnlyList<(StorageUsageSnapshot Snapshot, MetricsResourceAuthority Authority)> GetCapturedSources(StorageUsageFeature feature)
    {
        lock (this.sync) return this.SelectSources(feature, null, null).Select(source => (source, this.authorities.GetValueOrDefault((feature, source.PhysicalStoreKey)))).ToArray();
    }

    /// <summary>Creates a detached durable projection without listeners, sampling, or recording side effects.</summary>
    /// <example><code>var view = StorageUsageSnapshotService.Project(records, clock, services);</code></example>
    public static StorageUsageSnapshotService Project(IReadOnlyList<MetricsStorageRecord> records, TimeProvider clock, IServiceProvider services)
    {
        var projection = new StorageUsageSnapshotService(clock, services) { durableRead = true };

        projection.Restore(records);
        return projection;
    }

    /// <summary>Merges provisional cached state into a resolved physical source without duplicating inventory or alias history.</summary>
    /// <example><code>service.ResolvePhysicalStoreIdentity(StorageUsageFeature.Documents, provisionalKey, resolvedKey);</code></example>
    public void ResolvePhysicalStoreIdentity(StorageUsageFeature feature, string provisionalKey, string resolvedKey)
    {
        if (provisionalKey == resolvedKey) return;
        lock (this.sync)
        {
            this.storageRevision++;
            if (this.stores.Remove((feature, provisionalKey), out var previous))
            {
                previous = previous with { PhysicalStoreKey = resolvedKey, Totals = previous.Totals with { ScopeKey = resolvedKey }, Scopes = previous.Scopes.Select(scope => scope with { ScopeKey = HashHelper.ComputeSha256(resolvedKey + "|" + scope.Scope) }).ToArray() };

                var canonical = this.stores.GetValueOrDefault((feature, resolvedKey));
                this.stores[(feature, resolvedKey)] = canonical is null ? previous : canonical with
                {
                    Totals = Merge(canonical.Totals, previous.Totals), PhysicalSize = Merge(canonical.PhysicalSize, previous.PhysicalSize),
                    Bindings = canonical.Bindings.Concat(previous.Bindings).Distinct().ToArray(),
                    Scopes = canonical.Scopes.Concat(previous.Scopes).GroupBy(scope => scope.Scope, StringComparer.Ordinal).Select(group => group.Aggregate(Merge)).ToArray(),
                    LastSuccessfulCapture = canonical.LastSuccessfulCapture ?? previous.LastSuccessfulCapture
                };
            }

            foreach (var entry in this.histories.Where(pair => pair.Key.Feature == feature && pair.Key.Store == provisionalKey).ToArray())
            {
                var key = (feature, resolvedKey, entry.Key.Scope);
                var combined = this.histories.GetValueOrDefault(key) ?? [];
                combined = combined.Concat(entry.Value).OrderBy(point => point.RecordedAt).DistinctBy(point => point.RecordedAt).ToList();
                if (Trim(combined, this.Options(feature), clock.GetUtcNow())) this.PruneAuthorities(key, combined);
                this.histories[key] = combined;
                this.histories.Remove(entry.Key);
                // A provisional resource handle cannot authorize publication for its resolved identity.
                this.historyAuthorities.Remove(entry.Key);
            }

            this.authorities.Remove((feature, provisionalKey));
            foreach (var entry in this.observed.Where(pair => pair.Key.Feature == feature && pair.Key.Store == provisionalKey).ToArray())
            {
                var key = (feature, resolvedKey, entry.Key.Scope);
                if (!this.observed.TryGetValue(key, out var existing) || existing < entry.Value) this.observed[key] = entry.Value;
                this.observed.Remove(entry.Key);
            }
        }
    }

    /// <summary>Publishes one completed store attempt while preserving successful older fields.</summary>
    /// <example><code>service.Publish(snapshot);</code></example>
    public void Publish(StorageUsageSnapshot snapshot, MetricsResourceAuthority authority = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var options = this.Options(snapshot.Feature);
        lock (this.sync)
        {
            this.storageRevision++;
            var key = (snapshot.Feature, snapshot.PhysicalStoreKey);
            this.authorities[key] = authority;
            this.restoredStores.Remove(key);
            var previous = this.stores.GetValueOrDefault(key);
            var scopes = (previous?.Scopes ?? []).ToDictionary(item => item.Scope, Stale, StringComparer.Ordinal);
            foreach (var scope in snapshot.Scopes)
            {
                scopes[scope.Scope] = Merge(scope, scopes.GetValueOrDefault(scope.Scope));
                if (scope.SampleCount > 0 && snapshot.SampledRecords > 0)
                {
                    this.observed[(key.Feature, key.PhysicalStoreKey, scope.Scope)] = snapshot.CompletedAt;
                }
            }

            snapshot = snapshot with
            {
                Totals = Merge(snapshot.Totals, previous?.Totals),
                Bindings = snapshot.Bindings.Concat(previous?.Bindings ?? []).Distinct().ToArray(),
                Scopes = scopes.Values.OrderBy(item => item.Scope, StringComparer.Ordinal).ToArray(),
                PhysicalSize = previous is null ? snapshot.PhysicalSize : Merge(snapshot.PhysicalSize, previous.PhysicalSize),
                LastSuccessfulCapture = snapshot.LastSuccessfulCapture ?? previous?.LastSuccessfulCapture
            };

            this.stores[key] = snapshot;
            this.Append((key.Feature, key.PhysicalStoreKey, string.Empty), snapshot.Totals, options);
            foreach (var scope in snapshot.Scopes.Where(item => item.SampleCount > 0 && (item.ItemCount.Value.HasValue || item.DirectoryCount.Value.HasValue)))
            {
                this.Append((key.Feature, key.PhysicalStoreKey, scope.Scope), scope, options);
            }

            var expired = this.observed.Where(pair => pair.Key.Feature == snapshot.Feature && pair.Value < Cutoff(clock.GetUtcNow(), options.HistoryRetention)).Select(pair => pair.Key).ToArray();
            foreach (var scope in expired) this.Remove(scope);
            var excess = this.observed.Where(pair => pair.Key.Feature == snapshot.Feature)
                .OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key.Store, StringComparer.Ordinal).ThenBy(pair => pair.Key.Scope, StringComparer.Ordinal)
                .Skip(options.MaxScopesPerFeature).Select(pair => pair.Key).ToArray();
            foreach (var scope in excess) this.Remove(scope);
            if (excess.Length > 0)
            {
                foreach (var affected in excess.Select(scope => (scope.Feature, scope.Store)).Append(key).Distinct())
                {
                    this.stores[affected] = this.stores[affected] with { IsPartial = true, ReasonCode = "scope-cap" };
                }
            }

            // Unknown registered types are bounded by registration count, not by sampled container churn.
            foreach (var store in this.stores.Where(pair => pair.Key.Feature == snapshot.Feature).ToArray())
            {
                var registered = store.Value.Bindings.Select(binding => binding.LocationName ?? binding.DocumentType).ToHashSet(StringComparer.Ordinal);
                this.stores[store.Key] = store.Value with { Scopes = store.Value.Scopes.Where(item => registered.Contains(item.Scope) || this.observed.ContainsKey((store.Key.Feature, store.Key.Store, item.Scope))).ToArray() };
            }

            foreach (var history in this.histories.Where(pair => pair.Key.Feature == snapshot.Feature).ToArray())
            {
                if (Trim(history.Value, options, clock.GetUtcNow())) this.PruneAuthorities(history.Key, history.Value);
            }
        }
    }

    /// <inheritdoc />
    public StorageUsageSnapshot GetSnapshot(StorageUsageFeature feature, string clientId = null, string scope = null)
    {
        lock (this.sync)
        {
            var sources = this.SelectSources(feature, clientId, scope);
            if (sources.Length == 0)
            {
                var enabled = this.Enabled(feature);
                return new() { Feature = feature, State = enabled ? StorageUsageState.Unsupported : StorageUsageState.Disabled, ReasonCode = enabled ? "provider-unsupported" : "collection-disabled", Bindings = this.RegisteredBindings(feature) };
            }

            var values = sources.Select(source => this.SelectedTotals(source, clientId, scope)).ToArray();
            var state = sources.All(source => source.State == StorageUsageState.Disabled) ? StorageUsageState.Disabled
                : sources.All(source => source.State == StorageUsageState.Unsupported) ? StorageUsageState.Unsupported
                : sources.All(source => source.State == StorageUsageState.Pending) ? StorageUsageState.Pending
                : sources.All(source => source.State == StorageUsageState.Failed && !source.Totals.ItemCount.Value.HasValue && !source.PhysicalSize.AvailableSubtotal.HasValue) ? StorageUsageState.Failed
                : sources.Any(source => source.State is StorageUsageState.Failed or StorageUsageState.Stale) || values.Any(value => value.State == StorageUsageState.Stale) ? StorageUsageState.Stale
                : sources.Any(source => source.IsPartial) || values.Any(value => value.State != StorageUsageState.Available) ? StorageUsageState.Partial : StorageUsageState.Available;
            return new()
            {
                Feature = feature, StartedAt = sources.Min(source => source.StartedAt), CompletedAt = sources.Max(source => source.CompletedAt),
                LastSuccessfulCapture = sources.Select(source => source.LastSuccessfulCapture).Min(), State = state,
                Totals = Sum(values, scope ?? clientId ?? "feature", scope is not null ? (feature == StorageUsageFeature.Files ? StorageUsageScopeKind.Location : feature == StorageUsageFeature.Blobs ? StorageUsageScopeKind.Container : StorageUsageScopeKind.DocumentType) : clientId is not null ? StorageUsageScopeKind.Client : StorageUsageScopeKind.Feature),
                AvailableSubtotal = SumAvailable(values),
                PhysicalSize = new() { ReportedSubtotal = sources.Any(source => source.PhysicalSize.AvailableSubtotal.HasValue) ? sources.Sum(source => source.PhysicalSize.AvailableSubtotal.GetValueOrDefault()) : null, DataBytes = SumPhysical(sources, value => value.DataBytes), DimensionsBytes = feature == StorageUsageFeature.Files ? null : SumPhysical(sources, value => value.DimensionsBytes), UsesDirectoryGroup = feature == StorageUsageFeature.Files, DirectoriesBytes = feature == StorageUsageFeature.Files ? SumPhysical(sources, value => value.DirectoriesBytes) : null, DirectoriesCapturedAt = sources.Select(source => source.PhysicalSize.DirectoriesCapturedAt ?? source.PhysicalSize.CapturedAt).Min(), DirectoriesIsStale = sources.Any(source => source.PhysicalSize.DirectoriesIsStale), DataCapturedAt = sources.Select(source => source.PhysicalSize.DataCapturedAt ?? source.PhysicalSize.CapturedAt).Min(), DimensionsCapturedAt = sources.Select(source => source.PhysicalSize.DimensionsCapturedAt ?? source.PhysicalSize.CapturedAt).Min(), DataIsStale = sources.Any(source => source.PhysicalSize.DataIsStale), DimensionsIsStale = sources.Any(source => source.PhysicalSize.DimensionsIsStale), CapturedAt = sources.Select(source => source.PhysicalSize.CapturedAt).Min(), IsStale = sources.Any(source => source.PhysicalSize.IsStale) },
                Scopes = sources.SelectMany(source => source.Scopes).GroupBy(value => value.Scope, StringComparer.Ordinal).Select(group => Sum(feature == StorageUsageFeature.Files ? sources.Select(source => this.SelectedTotals(source, null, group.Key)).ToArray() : group.ToArray(), group.Key, group.First().ScopeKind)).OrderBy(value => value.Scope, StringComparer.Ordinal).ToArray(),
                Bindings = sources.SelectMany(source => source.Bindings).Distinct().ToArray(), Sources = sources,
                Capabilities = new() { SupportsItemCount = sources.Any(source => source.Capabilities.SupportsItemCount), SupportsPhysicalSize = sources.Any(source => source.Capabilities.SupportsPhysicalSize), SupportsSampling = sources.Any(source => source.Capabilities.SupportsSampling) },
                SampledRecords = sources.Sum(source => source.SampledRecords), IsPartial = sources.Any(source => source.IsPartial) || values.Any(value => value.State != StorageUsageState.Available),
                ReasonCode = sources.Select(source => source.ReasonCode).FirstOrDefault(value => value is not null)
            };
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<StorageUsageScopeSnapshot> GetHistory(StorageUsageHistoryQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (this.sync)
        {
            var sources = this.SelectSources(query.Feature, query.ClientId, query.Scope);
            var series = sources.Select(source =>
            {
                var scope = query.Scope ?? BindingScope(source, query.ClientId) ?? string.Empty;
                return this.histories.GetValueOrDefault((query.Feature, source.PhysicalStoreKey, scope)) ?? [];
            }).ToArray();
            var cutoff = Cutoff(clock.GetUtcNow(), this.EffectiveHistoryRetention(this.Options(query.Feature)));
            var times = series.SelectMany(points => points).Select(point => point.RecordedAt).Where(time => time >= cutoff).Distinct().Order().TakeLast(Math.Clamp(query.Take, 1, this.Options(query.Feature).MaxSamplesPerScope)).ToArray();
            var kind = query.Scope is not null
                ? query.Feature == StorageUsageFeature.Files ? StorageUsageScopeKind.Location : query.Feature == StorageUsageFeature.Documents ? StorageUsageScopeKind.DocumentType : StorageUsageScopeKind.Container
                : query.ClientId is not null ? StorageUsageScopeKind.Client : StorageUsageScopeKind.Feature;
            return Array.AsReadOnly(times.Select(time => Sum(series.Select(points => points.LastOrDefault(point => point.RecordedAt <= time) ?? new()).ToArray(), query.Scope ?? query.ClientId ?? "feature", kind))
                .TakeLast(Math.Clamp(query.Take, 1, this.Options(query.Feature).MaxSamplesPerScope)).ToArray());
        }
    }

    private StorageUsageSnapshot[] SelectSources(StorageUsageFeature feature, string clientId, string scope)
    {
        var selected = this.Select(feature, clientId).ToArray();
        var sources = selected.Where(source => (feature is StorageUsageFeature.Blobs or StorageUsageFeature.Files || scope is null || source.Bindings.Any(binding => (binding.LocationName ?? binding.DocumentType) == scope)) || source.Scopes.Any(value => value.Scope == scope)).ToArray();
        return sources.Length == 0 && scope is not null ? selected : sources;
    }

    private IEnumerable<StorageUsageSnapshot> Select(StorageUsageFeature feature, string clientId)
    {
        var all = this.stores.Values.Where(source => source.Feature == feature).ToArray();
        if (this.durableRead)
        {
            foreach (var source in all.Where(source => clientId is null || source.Bindings.Any(binding => binding.ClientId == clientId))) yield return source;
            yield break;
        }

        var registered = this.RegisteredBindings(feature).Select(binding => binding.ClientId).ToHashSet(StringComparer.Ordinal);
        var active = all.SelectMany(source => source.Bindings.Select(binding => new { Source = source, Binding = binding }))
            .Where(item => !this.restoredStores.Contains((item.Source.Feature, item.Source.PhysicalStoreKey)) || registered.Count == 0 || registered.Contains(item.Binding.ClientId))
            .GroupBy(item => item.Binding.ClientId, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.OrderByDescending(item => !this.restoredStores.Contains((item.Source.Feature, item.Source.PhysicalStoreKey)))
                .ThenByDescending(item => item.Source.CompletedAt).ThenBy(item => item.Source.PhysicalStoreKey, StringComparer.Ordinal).First().Source.PhysicalStoreKey, StringComparer.Ordinal);
        var sources = all.Select(source => source with { Bindings = source.Bindings.Where(binding => active.GetValueOrDefault(binding.ClientId) == source.PhysicalStoreKey).ToArray() })
            .Where(source => source.Bindings.Count > 0 || all.First(original => original.PhysicalStoreKey == source.PhysicalStoreKey).Bindings.Count == 0).ToArray();
        foreach (var source in sources)
        {
            if (clientId is null || source.Bindings.Any(binding => binding.ClientId == clientId)) yield return source;
        }

        foreach (var binding in this.RegisteredBindings(feature).Where(binding => (clientId is null || binding.ClientId == clientId) && !sources.Any(source => source.Bindings.Any(alias => alias.ClientId == binding.ClientId))))
        {
            var relational = feature == StorageUsageFeature.Files
                ? (services.GetService<IFileStorageProviderFactory>() as FileStorageProviderFactory)?.GetUsageRegistrations().Any(value => value.Binding.ClientId == binding.ClientId && value.CreateProvider is not null) == true
                : feature == StorageUsageFeature.Blobs
                ? services.GetServices<BlobStoreClientRegistration>().Any(value => value.Name == binding.ClientId && value.ProviderName.Contains("Entity", StringComparison.OrdinalIgnoreCase))
                : services.GetServices<DocumentStoreClientDescriptor>().Any(value => value.ClientId == binding.ClientId && value.ProviderName.Contains("Entity", StringComparison.OrdinalIgnoreCase));
            yield return new() { Feature = feature, PhysicalStoreKey = "registration:" + binding.ClientId, Bindings = [binding], State = !this.Enabled(feature) ? StorageUsageState.Disabled : relational ? StorageUsageState.Pending : StorageUsageState.Unsupported, IsPartial = true };
        }
    }

    private StorageUsageScopeSnapshot SelectedTotals(StorageUsageSnapshot source, string clientId, string scope)
    {
        scope ??= BindingScope(source, clientId);
        return scope is null ? source.Totals : source.Scopes.FirstOrDefault(value => value.Scope == scope) ?? new() { Scope = scope, State = StorageUsageState.Partial };
    }

    private static string BindingScope(StorageUsageSnapshot source, string clientId)
    {
        var binding = clientId is null ? null : source.Bindings.FirstOrDefault(value => value.ClientId == clientId);
        return binding?.LocationName ?? binding?.DocumentType;
    }

    private StorageUsageCollectionOptions Options(StorageUsageFeature feature) => feature == StorageUsageFeature.Files ? services.GetService<FileStorageOptions>()?.UsageCollection ?? new() : (feature == StorageUsageFeature.Blobs ? services.GetService<BlobStorageOptions>()?.UsageCollection : services.GetService<DocumentStorageOptions>()?.UsageCollection) ?? new();

    private bool Enabled(StorageUsageFeature feature) => this.Options(feature).Enabled && (feature == StorageUsageFeature.Files ? services.GetService<FileStorageOptions>() is not null : feature == StorageUsageFeature.Blobs ? services.GetService<BlobStorageOptions>()?.IsEnabled ?? false : services.GetService<DocumentStorageOptions>()?.IsEnabled ?? false);

    private IReadOnlyList<StorageUsageClientBinding> RegisteredBindings(StorageUsageFeature feature) => feature == StorageUsageFeature.Files
        ? (services.GetService<IFileStorageProviderFactory>() as FileStorageProviderFactory)?.GetUsageRegistrations().Select(value => value.Binding).ToArray() ?? []
        : feature == StorageUsageFeature.Blobs
        ? services.GetServices<BlobStoreClientRegistration>().Select(value => new StorageUsageClientBinding { ClientId = value.Name, ClientName = value.Name }).ToArray()
        : services.GetServices<DocumentStoreClientDescriptor>().Select(value => new StorageUsageClientBinding { ClientId = value.ClientId, ClientName = value.Name, DocumentType = value.TypeIdentity.Value }).ToArray();

    private void Append((StorageUsageFeature Feature, string Store, string Scope) key, StorageUsageScopeSnapshot point, StorageUsageCollectionOptions options)
    {
        if (!point.CapturedAt.HasValue) return;
        if (!this.histories.TryGetValue(key, out var points)) this.histories[key] = points = [];
        point = point with { RecordedAt = clock.GetUtcNow() };

        if (points.Count == 0 || points[^1].RecordedAt != point.RecordedAt)
        {
            points.Add(point);
            if (this.authorities.TryGetValue((key.Feature, key.Store), out var authority) && authority is not null)
            {
                if (!this.historyAuthorities.TryGetValue(key, out var captured)) this.historyAuthorities[key] = captured = [];
                captured[point.RecordedAt] = authority;
            }
        }

        // Publish trims each retained history once after applying scope bounds.
    }

    private void PruneAuthorities((StorageUsageFeature Feature, string Store, string Scope) key, List<StorageUsageScopeSnapshot> points)
    {
        var retained = points.Select(point => point.RecordedAt).ToHashSet();
        if (this.historyAuthorities.TryGetValue(key, out var authorities))
            foreach (var old in authorities.Keys.Where(at => !retained.Contains(at)).ToArray()) authorities.Remove(old);
    }

    private void Remove((StorageUsageFeature Feature, string Store, string Scope) key)
    {
        this.observed.Remove(key);
        this.histories.Remove(key);
        this.historyAuthorities.Remove(key);
    }

    private static DateTimeOffset Cutoff(DateTimeOffset now, TimeSpan retention) => retention >= now - DateTimeOffset.MinValue ? DateTimeOffset.MinValue : now - retention;

    private TimeSpan EffectiveHistoryRetention(StorageUsageCollectionOptions options)
    {
        var retained = this.persistenceRestored ? services.GetService<MetricsStorageOptions>()?.Retention ?? options.HistoryRetention : options.HistoryRetention;
        return retained > options.HistoryRetention ? retained : options.HistoryRetention;
    }

    private bool Trim(List<StorageUsageScopeSnapshot> points, StorageUsageCollectionOptions options, DateTimeOffset now)
    {
        var cutoff = Cutoff(now, this.EffectiveHistoryRetention(options));
        var removed = points.RemoveAll(point => point.RecordedAt < cutoff);
        if (points.Count > options.MaxSamplesPerScope)
        {
            removed += points.Count - options.MaxSamplesPerScope;
            points.RemoveRange(0, points.Count - options.MaxSamplesPerScope);
        }

        return removed > 0;
    }

    private static StorageUsageObservation Merge(StorageUsageObservation current, StorageUsageObservation previous) => current.Value.HasValue ? current : previous is null ? current : previous with { IsStale = true };

    private static StorageUsagePhysicalSize Merge(StorageUsagePhysicalSize current, StorageUsagePhysicalSize previous) => current with
    {
        UsesDirectoryGroup = current.UsesDirectoryGroup || previous.UsesDirectoryGroup, DirectoriesBytes = current.DirectoriesBytes ?? previous.DirectoriesBytes,
        DirectoriesCapturedAt = current.DirectoriesBytes.HasValue ? current.DirectoriesCapturedAt ?? current.CapturedAt : previous.DirectoriesCapturedAt ?? previous.CapturedAt,
        DirectoriesIsStale = current.DirectoriesIsStale || (!current.DirectoriesBytes.HasValue && previous.DirectoriesBytes.HasValue),
        DataBytes = current.DataBytes ?? previous.DataBytes, DimensionsBytes = current.DimensionsBytes ?? previous.DimensionsBytes,
        DataCapturedAt = current.DataBytes.HasValue ? current.DataCapturedAt ?? current.CapturedAt : previous.DataCapturedAt ?? previous.CapturedAt,
        DimensionsCapturedAt = current.DimensionsBytes.HasValue ? current.DimensionsCapturedAt ?? current.CapturedAt : previous.DimensionsCapturedAt ?? previous.CapturedAt,
        DataIsStale = current.DataIsStale || (!current.DataBytes.HasValue && previous.DataBytes.HasValue),
        DimensionsIsStale = current.DimensionsIsStale || (!current.DimensionsBytes.HasValue && previous.DimensionsBytes.HasValue),
        IsStale = current.IsStale || (!current.DirectoriesBytes.HasValue && previous.DirectoriesBytes.HasValue) || (!current.DataBytes.HasValue && previous.DataBytes.HasValue) || (!current.DimensionsBytes.HasValue && previous.DimensionsBytes.HasValue)
    };

    private static StorageUsageScopeSnapshot Merge(StorageUsageScopeSnapshot current, StorageUsageScopeSnapshot previous) => previous is null ? current : current with
    {
        ItemCount = Merge(current.ItemCount, previous.ItemCount), DirectoryCount = Merge(current.DirectoryCount, previous.DirectoryCount), PayloadBytes = Merge(current.PayloadBytes, previous.PayloadBytes), OriginalBytes = Merge(current.OriginalBytes, previous.OriginalBytes), StoredBytes = Merge(current.StoredBytes, previous.StoredBytes),
        State = (!current.OriginalBytes.Value.HasValue && previous.OriginalBytes.Value.HasValue) || (!current.PayloadBytes.Value.HasValue && previous.PayloadBytes.Value.HasValue) || (!current.DirectoryCount.Value.HasValue && previous.DirectoryCount.Value.HasValue) ? StorageUsageState.Stale : current.State
    };

    private static StorageUsageScopeSnapshot Stale(StorageUsageScopeSnapshot value) =>
        value is { State: StorageUsageState.Stale, SampleCount: 0, DirectoryCount.IsStale: true, PayloadBytes.IsStale: true, ItemCount.IsStale: true, OriginalBytes.IsStale: true, StoredBytes.IsStale: true }
            ? value
            : value with { DirectoryCount = value.DirectoryCount with { IsStale = true }, PayloadBytes = value.PayloadBytes with { IsStale = true }, ItemCount = value.ItemCount with { IsStale = true }, OriginalBytes = value.OriginalBytes with { IsStale = true }, StoredBytes = value.StoredBytes with { IsStale = true }, SampleCount = 0, State = StorageUsageState.Stale };

    private static long? SumPhysical(StorageUsageSnapshot[] sources, Func<StorageUsagePhysicalSize, long?> select) => sources.All(source => select(source.PhysicalSize).HasValue) ? sources.Sum(source => select(source.PhysicalSize).Value) : null;

    private static StorageUsageScopeSnapshot SumAvailable(StorageUsageScopeSnapshot[] values)
    {
        StorageUsageObservation Add(Func<StorageUsageScopeSnapshot, StorageUsageObservation> select)
        {
            var known = values.Select(select).Where(value => value.Value.HasValue).ToArray();
            return known.Length == 0 ? StorageUsageObservation.Unknown : new() { Value = known.Sum(value => value.Value.Value), CapturedAt = known.Min(value => value.CapturedAt), Quality = known.Any(value => value.Quality == StorageUsageQuality.Estimated) ? StorageUsageQuality.Estimated : StorageUsageQuality.DatabaseReported, IsStale = known.Any(value => value.IsStale) };
        }

        return new() { Scope = "available-subtotal", ScopeKind = StorageUsageScopeKind.Feature, State = StorageUsageState.Partial, ItemCount = Add(value => value.ItemCount), DirectoryCount = Add(value => value.DirectoryCount), PayloadBytes = Add(value => value.PayloadBytes), OriginalBytes = Add(value => value.OriginalBytes), StoredBytes = Add(value => value.StoredBytes) };
    }

    private static StorageUsageScopeSnapshot Sum(StorageUsageScopeSnapshot[] values, string scope, StorageUsageScopeKind kind)
    {
        StorageUsageObservation Add(Func<StorageUsageScopeSnapshot, StorageUsageObservation> select)
        {
            var observations = values.Select(select).ToArray();
            return observations.Length == 0 || observations.Any(value => !value.Value.HasValue) ? StorageUsageObservation.Unknown
                : new() { Value = observations.Sum(value => value.Value.Value), CapturedAt = observations.Min(value => value.CapturedAt), Quality = observations.Any(value => value.Quality == StorageUsageQuality.Estimated) ? StorageUsageQuality.Estimated : StorageUsageQuality.DatabaseReported, IsStale = observations.Any(value => value.IsStale) };
        }

        return new() { RecordedAt = values.Select(value => value.RecordedAt).DefaultIfEmpty().Max(), Scope = scope, ScopeKind = kind, ItemCount = Add(value => value.ItemCount), DirectoryCount = Add(value => value.DirectoryCount), PayloadBytes = Add(value => value.PayloadBytes), OriginalBytes = Add(value => value.OriginalBytes), StoredBytes = Add(value => value.StoredBytes), SampleCount = values.Sum(value => value.SampleCount), State = values.Any(value => value.State == StorageUsageState.Stale) ? StorageUsageState.Stale : values.All(value => value.State == StorageUsageState.Available) ? StorageUsageState.Available : StorageUsageState.Partial };
    }
}
