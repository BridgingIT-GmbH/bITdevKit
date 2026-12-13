// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

/// <summary>Estimates usage from a complete bounded sample and an independent catalog row estimate.</summary>
/// <example><code>var snapshot = StorageUsageEstimator.Estimate(capture, options);</code></example>
public static class StorageUsageEstimator
{
    /// <summary>Produces immutable estimates without interpreting an absent sample as zero.</summary>
    /// <example><code>var view = StorageUsageEstimator.Estimate(capture, options);</code></example>
    public static StorageUsageSnapshot Estimate(StorageUsageCapture capture, StorageUsageCollectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(capture);
        ArgumentNullException.ThrowIfNull(options);
        if (capture.Descriptor.Feature == StorageUsageFeature.Files) return EstimateFiles(capture, options);
        var samples = capture.Sample;
        var total = capture.ItemCount.Value;
        var usable = capture.SampleComplete && samples.Count >= options.MinimumScopeSampleCount && samples.Count <= options.MaxSampleRows &&
            total is > 0 && samples.Count <= total && samples.All(sample => !string.IsNullOrEmpty(sample.Scope) && sample.OriginalBytes >= 0 && sample.StoredBytes >= 0);
        var metadataBytes = samples.Sum(sample => (long)System.Text.Encoding.UTF8.GetByteCount(sample.Scope ?? string.Empty) + 16);
        usable &= metadataBytes <= options.MaxSampleMetadataBytes;
        var groups = samples.Where(sample => !string.IsNullOrEmpty(sample.Scope)).GroupBy(sample => sample.Scope, StringComparer.Ordinal)
            .ToDictionary(group => group.Key, group => group.ToArray(), StringComparer.Ordinal);
        var names = samples.Select(sample => sample.Scope).Where(name => !string.IsNullOrEmpty(name))
            .Concat(capture.Descriptor.Bindings.Select(binding => binding.DocumentType).Where(name => !string.IsNullOrEmpty(name))).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        var scopes = names.Select(name => CreateScope(name, capture.Descriptor.Feature == StorageUsageFeature.Blobs ? StorageUsageScopeKind.Container : StorageUsageScopeKind.DocumentType,
            groups.GetValueOrDefault(name) ?? [], usable, total.GetValueOrDefault(), samples.Count, capture.CompletedAt, options.MinimumScopeSampleCount) with { ScopeKey = HashHelper.ComputeSha256(capture.Descriptor.PhysicalStoreKey + "|" + name) }).ToArray();
        var totals = CreateScope("feature", StorageUsageScopeKind.Feature, samples, usable, total.GetValueOrDefault(), samples.Count, capture.CompletedAt, options.MinimumScopeSampleCount)
            with { ItemCount = capture.ItemCount, ScopeKey = capture.Descriptor.PhysicalStoreKey };
        var known = capture.ItemCount.Value.HasValue || capture.PhysicalSize.DataBytes.HasValue || capture.PhysicalSize.DimensionsBytes.HasValue;
        return new()
        {
            Feature = capture.Descriptor.Feature,
            DatabaseKey = capture.Descriptor.DatabaseKey,
            PhysicalStoreKey = capture.Descriptor.PhysicalStoreKey,
            StartedAt = capture.StartedAt,
            CompletedAt = capture.CompletedAt,
            LastSuccessfulCapture = known || usable ? capture.CompletedAt : null,
            Totals = totals,
            AvailableSubtotal = totals,
            PhysicalSize = capture.PhysicalSize,
            Scopes = scopes,
            Bindings = capture.Descriptor.Bindings,
            Capabilities = capture.Descriptor.Capabilities,
            SampledRecords = usable ? samples.Count : 0,
            State = usable ? StorageUsageState.Available : capture.State == StorageUsageState.Available ? StorageUsageState.Partial : capture.State,
            ReasonCode = capture.ReasonCode,
            IsPartial = !usable || scopes.Any(scope => scope.State != StorageUsageState.Available)
        };
    }

    private static StorageUsageSnapshot EstimateFiles(StorageUsageCapture capture, StorageUsageCollectionOptions options)
    {
        var fileView = Estimate(capture with { Descriptor = capture.Descriptor with { Feature = StorageUsageFeature.Blobs } }, options);
        var directoryView = Estimate(capture with { Descriptor = capture.Descriptor with { Feature = StorageUsageFeature.Blobs }, ItemCount = capture.DirectoryCount, Sample = capture.DirectorySample, SampleComplete = capture.DirectorySampleComplete }, options);
        var fileScopes = fileView.Scopes.ToDictionary(scope => scope.Scope, StringComparer.Ordinal);
        var directoryScopes = directoryView.Scopes.ToDictionary(scope => scope.Scope, StringComparer.Ordinal);
        var names = fileScopes.Keys.Concat(directoryScopes.Keys)
            .Concat(capture.Descriptor.Bindings.Select(binding => binding.LocationName).Where(name => name is not null)).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        StorageUsageScopeSnapshot Combine(StorageUsageScopeSnapshot file, StorageUsageScopeSnapshot directory, string name, StorageUsageScopeKind kind) => new()
        {
            Scope = name, ScopeKind = kind, ScopeKey = HashHelper.ComputeSha256(capture.Descriptor.PhysicalStoreKey + "|" + name),
            ItemCount = file?.ItemCount ?? StorageUsageObservation.Unknown,
            PayloadBytes = file?.StoredBytes ?? StorageUsageObservation.Unknown,
            DirectoryCount = directory?.ItemCount ?? StorageUsageObservation.Unknown,
            SampleCount = (fileView.SampledRecords > 0 ? file?.SampleCount ?? 0 : 0) + (directoryView.SampledRecords > 0 ? directory?.SampleCount ?? 0 : 0),
            State = file?.ItemCount.Value.HasValue == true && file.StoredBytes.Value.HasValue && directory?.ItemCount.Value.HasValue == true ? StorageUsageState.Available : StorageUsageState.Partial
        };
        var scopes = names.Select(name => Combine(fileScopes.GetValueOrDefault(name), directoryScopes.GetValueOrDefault(name), name, StorageUsageScopeKind.Location)).ToArray();
        var totals = Combine(fileView.Totals, directoryView.Totals, "feature", StorageUsageScopeKind.Feature);
        return fileView with
        {
            Feature = StorageUsageFeature.Files, Bindings = capture.Descriptor.Bindings, Totals = totals, AvailableSubtotal = totals,
            Scopes = scopes, PhysicalSize = capture.PhysicalSize,
            SampledRecords = fileView.SampledRecords + directoryView.SampledRecords,
            LastSuccessfulCapture = capture.DirectoryCount.Value.HasValue || capture.PhysicalSize.DirectoriesBytes.HasValue ? capture.CompletedAt : fileView.LastSuccessfulCapture,
            IsPartial = totals.State != StorageUsageState.Available || scopes.Any(scope => scope.State != StorageUsageState.Available),
            State = capture.State is StorageUsageState.Failed or StorageUsageState.Stale or StorageUsageState.Disabled or StorageUsageState.Unsupported ? capture.State : totals.State
        };
    }

    private static StorageUsageScopeSnapshot CreateScope(string scope, StorageUsageScopeKind kind, IReadOnlyList<StorageUsageSample> samples,
        bool usable, double total, int sampleCount, DateTimeOffset capturedAt, int minimum)
    {
        var enough = usable && samples.Count >= minimum && sampleCount > 0;
        StorageUsageObservation Observe(double value) => new() { Value = value, CapturedAt = capturedAt, Quality = StorageUsageQuality.Estimated };
        return new()
        {
            Scope = scope,
            ScopeKind = kind,
            ItemCount = enough ? Observe(total * samples.Count / sampleCount) : StorageUsageObservation.Unknown,
            OriginalBytes = enough ? Observe(total * samples.Sum(sample => (double)sample.OriginalBytes) / sampleCount) : StorageUsageObservation.Unknown,
            StoredBytes = enough ? Observe(total * samples.Sum(sample => (double)sample.StoredBytes) / sampleCount) : StorageUsageObservation.Unknown,
            SampleCount = samples.Count,
            State = enough ? StorageUsageState.Available : StorageUsageState.Partial
        };
    }
}
