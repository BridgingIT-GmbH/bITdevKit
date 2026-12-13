// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using System.Text.Json.Serialization;

/// <summary>Identifies the storage feature measured by a snapshot.</summary>
/// <example><code>var value = StorageUsageFeature.Blobs;</code></example>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StorageUsageFeature
{
    /// <summary>Identifies blobs observations.</summary>
    Blobs,

    /// <summary>Identifies documents observations.</summary>
    Documents,

    /// <summary>Identifies file storage observations.</summary>
    Files,
}

/// <summary>Describes the source quality of one observed number.</summary>
/// <example><code>var value = StorageUsageQuality.Unknown;</code></example>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StorageUsageQuality
{
    /// <summary>Identifies unknown observations.</summary>
    Unknown,

    /// <summary>Identifies estimated observations.</summary>
    Estimated,

    /// <summary>Identifies values read from database system metadata.</summary>
    DatabaseReported,
}

/// <summary>Describes availability separately from a measurement's numeric quality.</summary>
/// <example><code>var value = StorageUsageState.Pending;</code></example>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StorageUsageState
{
    /// <summary>Identifies pending observations.</summary>
    Pending,

    /// <summary>Identifies available observations.</summary>
    Available,

    /// <summary>Identifies partial observations.</summary>
    Partial,

    /// <summary>Identifies stale observations.</summary>
    Stale,

    /// <summary>Identifies disabled observations.</summary>
    Disabled,

    /// <summary>Identifies unsupported observations.</summary>
    Unsupported,

    /// <summary>Identifies failed observations.</summary>
    Failed,
}

/// <summary>Identifies an aggregation boundary without using item identifiers.</summary>
/// <example><code>var value = StorageUsageScopeKind.Feature;</code></example>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StorageUsageScopeKind
{
    /// <summary>Identifies feature observations.</summary>
    Feature,

    /// <summary>Identifies client observations.</summary>
    Client,

    /// <summary>Identifies observations for a registered document type.</summary>
    DocumentType,

    /// <summary>Identifies container observations.</summary>
    Container,

    /// <summary>Identifies a persisted file storage location.</summary>
    Location,
}

/// <summary>Contains one nullable value and its original capture time.</summary>
/// <example><code>var snapshot = new StorageUsageObservation();</code></example>
public sealed record StorageUsageObservation
{
    private double? value;

    /// <summary>Gets the finite nonnegative value, or null when unavailable.</summary>
    /// <example><code>var count = snapshot.Value;</code></example>
    public double? Value
    {
        get => this.value;
        init
        {
            if (value is { } number && (!double.IsFinite(number) || number < 0))
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            this.value = value;
        }
    }

    /// <summary>Gets when the value was observed, independently of later failed attempts.</summary>
    /// <example><code>var value = snapshot.CapturedAt;</code></example>
    public DateTimeOffset? CapturedAt { get; init; }

    /// <summary>Gets whether the number is estimated or database reported.</summary>
    /// <example><code>var value = snapshot.Quality;</code></example>
    public StorageUsageQuality Quality { get; init; }

    /// <summary>Gets whether the value is retained from a previous successful attempt.</summary>
    /// <example><code>var value = snapshot.IsStale;</code></example>
    public bool IsStale { get; init; }

    /// <summary>Creates an unknown observation without inventing a numeric zero.</summary>
    /// <example><code>var unknown = StorageUsageObservation.Unknown;</code></example>
    public static StorageUsageObservation Unknown => new();
}

/// <summary>Contains provider-reported feature allocation grouped without duplicate objects.</summary>
/// <example><code>var snapshot = new StorageUsagePhysicalSize();</code></example>
public sealed record StorageUsagePhysicalSize
{
    private long? dataBytes;
    private long? dimensionsBytes;
    private long? directoriesBytes;
    private long? reportedSubtotal;
    private DateTimeOffset? capturedAt;

    /// <summary>Gets item and payload allocation including indexes.</summary>
    /// <example><code>var value = snapshot.DataBytes;</code></example>
    public long? DataBytes
    {
        get => this.dataBytes;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value.GetValueOrDefault()); this.dataBytes = value; }
    }

    /// <summary>Gets combined Dimensions and name-table allocation including indexes.</summary>
    /// <example><code>var value = snapshot.DimensionsBytes;</code></example>
    public long? DimensionsBytes
    {
        get => this.dimensionsBytes;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value.GetValueOrDefault()); this.dimensionsBytes = value; }
    }

    /// <summary>Gets whether the secondary allocation group contains directories rather than Dimensions.</summary>
    /// <example><code>var directories = size.UsesDirectoryGroup;</code></example>
    public bool UsesDirectoryGroup { get; init; }

    /// <summary>Gets directory relation allocation including indexes, or null when unavailable.</summary>
    /// <example><code>var bytes = size.DirectoriesBytes;</code></example>
    public long? DirectoriesBytes
    {
        get => this.directoriesBytes;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value.GetValueOrDefault()); this.directoriesBytes = value; }
    }

    /// <summary>Gets when directory allocation was observed.</summary>
    /// <example><code>var time = size.DirectoriesCapturedAt;</code></example>
    public DateTimeOffset? DirectoriesCapturedAt { get; init; }

    /// <summary>Gets whether directory allocation is retained from an older attempt.</summary>
    /// <example><code>var stale = size.DirectoriesIsStale;</code></example>
    public bool DirectoriesIsStale { get; init; }

    /// <summary>Gets when allocation metadata was read.</summary>
    /// <example><code>var value = snapshot.CapturedAt;</code></example>
    public DateTimeOffset? CapturedAt
    {
        get => this.DataCapturedAt.HasValue || this.DimensionsCapturedAt.HasValue || this.DirectoriesCapturedAt.HasValue
            ? new[] { this.DataCapturedAt, this.DimensionsCapturedAt, this.DirectoriesCapturedAt }.Where(value => value.HasValue).Min() : this.capturedAt;
        init => this.capturedAt = value;
    }

    /// <summary>Gets whether allocation comes from an older successful attempt.</summary>
    /// <example><code>var value = snapshot.IsStale;</code></example>
    public bool IsStale { get; init; }

    /// <summary>Gets the original observation time of the data allocation group.</summary>
    /// <example><code>var time = size.DataCapturedAt ?? size.CapturedAt;</code></example>
    public DateTimeOffset? DataCapturedAt { get; init; }

    /// <summary>Gets the original observation time of the Dimensions allocation group.</summary>
    /// <example><code>var time = size.DimensionsCapturedAt ?? size.CapturedAt;</code></example>
    public DateTimeOffset? DimensionsCapturedAt { get; init; }

    /// <summary>Gets whether data allocation was retained from an older attempt.</summary>
    /// <example><code>var stale = size.DataIsStale;</code></example>
    public bool DataIsStale { get; init; }

    /// <summary>Gets whether Dimensions allocation was retained from an older attempt.</summary>
    /// <example><code>var stale = size.DimensionsIsStale;</code></example>
    public bool DimensionsIsStale { get; init; }

    /// <summary>Gets a known allocation subtotal when some physical sources are unavailable.</summary>
    /// <example><code>var subtotal = snapshot.ReportedSubtotal;</code></example>
    public long? ReportedSubtotal
    {
        get => this.reportedSubtotal;
        init { ArgumentOutOfRangeException.ThrowIfNegative(value.GetValueOrDefault()); this.reportedSubtotal = value; }
    }

    /// <summary>Gets the total only when both allocation groups are known.</summary>
    /// <example><code>var bytes = snapshot.TotalBytes;</code></example>
    public long? TotalBytes => this.DataBytes is { } data && (this.UsesDirectoryGroup ? this.DirectoriesBytes : this.DimensionsBytes) is { } dimensions ? checked(data + dimensions) : null;

    /// <summary>Gets available allocation without claiming missing groups are zero.</summary>
    /// <example><code>var subtotal = snapshot.AvailableSubtotal;</code></example>
    public long? AvailableSubtotal => this.ReportedSubtotal ?? (this.DataBytes.HasValue || this.DimensionsBytes.HasValue || this.DirectoriesBytes.HasValue ? checked(this.DataBytes.GetValueOrDefault() + this.DimensionsBytes.GetValueOrDefault() + this.DirectoriesBytes.GetValueOrDefault()) : null);
}

/// <summary>Connects a registered client alias to a physical namespace.</summary>
/// <example><code>var snapshot = new StorageUsageClientBinding();</code></example>
public sealed record StorageUsageClientBinding
{
    /// <summary>Gets the registered dashboard client identifier.</summary>
    /// <example><code>var value = snapshot.ClientId;</code></example>
    public string ClientId { get; init; }

    /// <summary>Gets the configured client name.</summary>
    /// <example><code>var value = snapshot.ClientName;</code></example>
    public string ClientName { get; init; }

    /// <summary>Gets the persisted file location represented by this registered provider.</summary>
    /// <example><code>var location = binding.LocationName;</code></example>
    public string LocationName { get; init; }

    /// <summary>Gets the registered document type identity, or null for a blob client.</summary>
    /// <example><code>var value = snapshot.DocumentType;</code></example>
    public string DocumentType { get; init; }
}

/// <summary>Contains a scope estimate without downloading the stored content.</summary>
/// <example><code>var snapshot = new StorageUsageScopeSnapshot();</code></example>
public sealed record StorageUsageScopeSnapshot
{
    /// <summary>Gets when this historical point was recorded; individual fields retain their observation times.</summary>
    /// <example><code>var time = point.RecordedAt;</code></example>
    public DateTimeOffset RecordedAt { get; init; }

    /// <summary>Gets the opaque physical-store and exact-scope identity when measuring one source.</summary>
    /// <example><code>var key = scope.ScopeKey;</code></example>
    public string ScopeKey { get; init; }

    /// <summary>Gets the container, document type, or summary scope.</summary>
    /// <example><code>var value = snapshot.Scope;</code></example>
    public string Scope { get; init; }

    /// <summary>Gets the aggregation kind.</summary>
    /// <example><code>var value = snapshot.ScopeKind;</code></example>
    public StorageUsageScopeKind ScopeKind { get; init; }

    /// <summary>Gets the item-count observation.</summary>
    /// <example><code>var value = snapshot.ItemCount;</code></example>
    public StorageUsageObservation ItemCount { get; init; } = StorageUsageObservation.Unknown;

    /// <summary>Gets the number of persisted directories, including roots and implicit parents.</summary>
    /// <example><code>var count = scope.DirectoryCount.Value;</code></example>
    public StorageUsageObservation DirectoryCount { get; init; } = StorageUsageObservation.Unknown;

    /// <summary>Gets file payload bytes without claiming compression provenance.</summary>
    /// <example><code>var bytes = scope.PayloadBytes.Value;</code></example>
    public StorageUsageObservation PayloadBytes { get; init; } = StorageUsageObservation.Unknown;

    /// <summary>Gets the original serialized payload-byte observation.</summary>
    /// <example><code>var value = snapshot.OriginalBytes;</code></example>
    public StorageUsageObservation OriginalBytes { get; init; } = StorageUsageObservation.Unknown;

    /// <summary>Gets the final transformed payload-byte observation.</summary>
    /// <example><code>var value = snapshot.StoredBytes;</code></example>
    public StorageUsageObservation StoredBytes { get; init; } = StorageUsageObservation.Unknown;

    /// <summary>Gets how many sampled records belong to this scope.</summary>
    /// <example><code>var value = snapshot.SampleCount;</code></example>
    public int SampleCount { get; init; }

    /// <summary>Gets availability of the scope measurements.</summary>
    /// <example><code>var value = snapshot.State;</code></example>
    public StorageUsageState State { get; init; } = StorageUsageState.Pending;

    /// <summary>Gets stored/original bytes from the same observation, or null for an unknown or zero denominator.</summary>
    /// <example><code>var ratio = snapshot.CompressionRatio;</code></example>
    public double? CompressionRatio => this.OriginalBytes.Value is > 0 && this.StoredBytes.Value.HasValue && this.OriginalBytes.CapturedAt == this.StoredBytes.CapturedAt ? this.StoredBytes.Value.Value / this.OriginalBytes.Value.Value : null;

    /// <summary>Gets bytes saved; negative values represent expansion.</summary>
    /// <example><code>var saved = snapshot.BytesSaved;</code></example>
    public double? BytesSaved => this.OriginalBytes.Value.HasValue && this.StoredBytes.Value.HasValue && this.OriginalBytes.CapturedAt == this.StoredBytes.CapturedAt ? this.OriginalBytes.Value.Value - this.StoredBytes.Value.Value : null;

    /// <summary>Gets the oldest capture time of available numeric observations.</summary>
    /// <example><code>var captured = snapshot.CapturedAt;</code></example>
    public DateTimeOffset? CapturedAt => new[] { this.ItemCount.CapturedAt, this.DirectoryCount.CapturedAt, this.PayloadBytes.CapturedAt, this.OriginalBytes.CapturedAt, this.StoredBytes.CapturedAt }.Where(value => value.HasValue).Min();
}

/// <summary>Contains only the scalar metadata needed for sampling.</summary>
/// <example><code>var snapshot = new StorageUsageSample();</code></example>
public sealed record StorageUsageSample
{
    /// <summary>Gets the exact container or document type.</summary>
    /// <example><code>var value = snapshot.Scope;</code></example>
    public string Scope { get; init; }

    /// <summary>Gets untransformed payload bytes.</summary>
    /// <example><code>var value = snapshot.OriginalBytes;</code></example>
    public long OriginalBytes { get; init; }

    /// <summary>Gets final persisted payload bytes.</summary>
    /// <example><code>var value = snapshot.StoredBytes;</code></example>
    public long StoredBytes { get; init; }
}

/// <summary>Describes safe optional diagnostics for a physical feature store.</summary>
/// <example><code>var snapshot = new StorageUsageProviderDescriptor();</code></example>
public sealed record StorageUsageProviderDescriptor
{
    /// <summary>Gets the storage feature.</summary>
    /// <example><code>var value = snapshot.Feature;</code></example>
    public StorageUsageFeature Feature { get; init; }

    /// <summary>Gets the opaque process-local database concurrency key.</summary>
    /// <example><code>var value = snapshot.DatabaseKey;</code></example>
    public string DatabaseKey { get; init; }

    /// <summary>Gets the opaque feature/table-set identity.</summary>
    /// <example><code>var value = snapshot.PhysicalStoreKey;</code></example>
    public string PhysicalStoreKey { get; init; }

    /// <summary>Gets whether physical table namespaces were resolved against provider catalogs.</summary>
    /// <example><code>var resolved = descriptor.IsPhysicalIdentityResolved;</code></example>
    public bool IsPhysicalIdentityResolved { get; init; }

    /// <summary>Gets the effective optional measurement capabilities.</summary>
    /// <example><code>var value = snapshot.Capabilities;</code></example>
    public StorageUsageCapabilities Capabilities { get; init; } = StorageUsageCapabilities.Unsupported;

    private IReadOnlyList<StorageUsageClientBinding> bindings = Array.AsReadOnly(Array.Empty<StorageUsageClientBinding>());

    /// <summary>Gets registered aliases without copying their histories.</summary>
    /// <example><code>var values = snapshot.Bindings;</code></example>
    public IReadOnlyList<StorageUsageClientBinding> Bindings
    {
        get => this.bindings;
        init => this.bindings = Array.AsReadOnly((value ?? []).ToArray());
    }
}

/// <summary>Contains the catalog result and bounded sample of one provider attempt.</summary>
/// <example><code>var snapshot = new StorageUsageCapture();</code></example>
public sealed record StorageUsageCapture
{
    /// <summary>Gets the physical source and registered aliases.</summary>
    /// <example><code>var value = snapshot.Descriptor;</code></example>
    public StorageUsageProviderDescriptor Descriptor { get; init; } = new();

    /// <summary>Gets when the attempt began.</summary>
    /// <example><code>var value = snapshot.StartedAt;</code></example>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>Gets when the attempt ended.</summary>
    /// <example><code>var value = snapshot.CompletedAt;</code></example>
    public DateTimeOffset CompletedAt { get; init; }

    /// <summary>Gets the primary-relation catalog row estimate.</summary>
    /// <example><code>var value = snapshot.ItemCount;</code></example>
    public StorageUsageObservation ItemCount { get; init; } = StorageUsageObservation.Unknown;

    /// <summary>Gets the independent directory-relation catalog estimate for File Storage.</summary>
    /// <example><code>var count = capture.DirectoryCount.Value;</code></example>
    public StorageUsageObservation DirectoryCount { get; init; } = StorageUsageObservation.Unknown;

    private IReadOnlyList<StorageUsageSample> directorySample = Array.AsReadOnly(Array.Empty<StorageUsageSample>());

    /// <summary>Gets the bounded directory location sample without paths or payloads.</summary>
    /// <example><code>var rows = capture.DirectorySample;</code></example>
    public IReadOnlyList<StorageUsageSample> DirectorySample
    {
        get => this.directorySample;
        init => this.directorySample = Array.AsReadOnly((value ?? []).ToArray());
    }

    /// <summary>Gets whether the complete directory sample fits its allocated resource budget.</summary>
    /// <example><code>var complete = capture.DirectorySampleComplete;</code></example>
    public bool DirectorySampleComplete { get; init; }

    /// <summary>Gets grouped provider-reported allocation.</summary>
    /// <example><code>var value = snapshot.PhysicalSize;</code></example>
    public StorageUsagePhysicalSize PhysicalSize { get; init; } = new();

    private IReadOnlyList<StorageUsageSample> sample = Array.AsReadOnly(Array.Empty<StorageUsageSample>());

    /// <summary>Gets a bounded complete metadata sample, never payloads.</summary>
    /// <example><code>var values = snapshot.Sample;</code></example>
    public IReadOnlyList<StorageUsageSample> Sample
    {
        get => this.sample;
        init => this.sample = Array.AsReadOnly((value ?? []).ToArray());
    }

    /// <summary>Gets whether the full selected sample fits the resource limits.</summary>
    /// <example><code>var value = snapshot.SampleComplete;</code></example>
    public bool SampleComplete { get; init; }

    /// <summary>Gets the attempt state.</summary>
    /// <example><code>var value = snapshot.State;</code></example>
    public StorageUsageState State { get; init; } = StorageUsageState.Partial;

    /// <summary>Gets a safe bounded failure or limitation code.</summary>
    /// <example><code>var value = snapshot.ReasonCode;</code></example>
    public string ReasonCode { get; init; }
}

/// <summary>Contains immutable process-local usage observations for a feature or physical store.</summary>
/// <example><code>var snapshot = new StorageUsageSnapshot();</code></example>
public sealed record StorageUsageSnapshot
{
    /// <summary>Gets the storage feature.</summary>
    /// <example><code>var value = snapshot.Feature;</code></example>
    public StorageUsageFeature Feature { get; init; }

    /// <summary>Gets the opaque database gate identity.</summary>
    /// <example><code>var value = snapshot.DatabaseKey;</code></example>
    public string DatabaseKey { get; init; }

    /// <summary>Gets the opaque physical feature-store identity.</summary>
    /// <example><code>var value = snapshot.PhysicalStoreKey;</code></example>
    public string PhysicalStoreKey { get; init; }

    /// <summary>Gets the start of the latest attempt.</summary>
    /// <example><code>var value = snapshot.StartedAt;</code></example>
    public DateTimeOffset StartedAt { get; init; }

    /// <summary>Gets the end of the latest attempt.</summary>
    /// <example><code>var value = snapshot.CompletedAt;</code></example>
    public DateTimeOffset CompletedAt { get; init; }

    /// <summary>Gets the most recent successful observation time.</summary>
    /// <example><code>var value = snapshot.LastSuccessfulCapture;</code></example>
    public DateTimeOffset? LastSuccessfulCapture { get; init; }

    /// <summary>Gets the available numeric subtotal, explicitly separate from complete feature totals.</summary>
    /// <example><code>var knownItems = snapshot.AvailableSubtotal.ItemCount.Value;</code></example>
    public StorageUsageScopeSnapshot AvailableSubtotal { get; init; } = new();

    /// <summary>Gets independently collected feature/store totals.</summary>
    /// <example><code>var value = snapshot.Totals;</code></example>
    public StorageUsageScopeSnapshot Totals { get; init; } = new() { ScopeKind = StorageUsageScopeKind.Feature };

    /// <summary>Gets data and Dimensions allocation groups.</summary>
    /// <example><code>var value = snapshot.PhysicalSize;</code></example>
    public StorageUsagePhysicalSize PhysicalSize { get; init; } = new();

    private IReadOnlyList<StorageUsageScopeSnapshot> scopes = Array.AsReadOnly(Array.Empty<StorageUsageScopeSnapshot>());

    /// <summary>Gets available or explicitly unknown scopes.</summary>
    /// <example><code>var values = snapshot.Scopes;</code></example>
    public IReadOnlyList<StorageUsageScopeSnapshot> Scopes
    {
        get => this.scopes;
        init => this.scopes = Array.AsReadOnly((value ?? []).ToArray());
    }

    private IReadOnlyList<StorageUsageClientBinding> bindings = Array.AsReadOnly(Array.Empty<StorageUsageClientBinding>());

    /// <summary>Gets registered aliases for selection.</summary>
    /// <example><code>var values = snapshot.Bindings;</code></example>
    public IReadOnlyList<StorageUsageClientBinding> Bindings
    {
        get => this.bindings;
        init => this.bindings = Array.AsReadOnly((value ?? []).ToArray());
    }

    private IReadOnlyList<StorageUsageSnapshot> sources = Array.AsReadOnly(Array.Empty<StorageUsageSnapshot>());

    /// <summary>Gets physical sources of an aggregated view.</summary>
    /// <example><code>var values = snapshot.Sources;</code></example>
    public IReadOnlyList<StorageUsageSnapshot> Sources
    {
        get => this.sources;
        init => this.sources = Array.AsReadOnly((value ?? []).ToArray());
    }

    /// <summary>Gets effective optional collection capabilities.</summary>
    /// <example><code>var value = snapshot.Capabilities;</code></example>
    public StorageUsageCapabilities Capabilities { get; init; } = StorageUsageCapabilities.Unsupported;

    /// <summary>Gets current collection availability.</summary>
    /// <example><code>var value = snapshot.State;</code></example>
    public StorageUsageState State { get; init; } = StorageUsageState.Pending;

    /// <summary>Gets a safe collection status code.</summary>
    /// <example><code>var value = snapshot.ReasonCode;</code></example>
    public string ReasonCode { get; init; }

    /// <summary>Gets the accepted metadata sample size.</summary>
    /// <example><code>var value = snapshot.SampledRecords;</code></example>
    public int SampledRecords { get; init; }

    /// <summary>Gets whether source or scope coverage is incomplete.</summary>
    /// <example><code>var value = snapshot.IsPartial;</code></example>
    public bool IsPartial { get; init; }
}

/// <summary>Selects bounded cached history without database work.</summary>
/// <example><code>var snapshot = new StorageUsageHistoryQuery();</code></example>
public sealed record StorageUsageHistoryQuery
{
    /// <summary>Gets the requested feature.</summary>
    /// <example><code>var value = snapshot.Feature;</code></example>
    public StorageUsageFeature Feature { get; init; }

    /// <summary>Gets an optional registered client filter.</summary>
    /// <example><code>var value = snapshot.ClientId;</code></example>
    public string ClientId { get; init; }

    /// <summary>Gets an optional exact container/type filter.</summary>
    /// <example><code>var value = snapshot.Scope;</code></example>
    public string Scope { get; init; }

    /// <summary>Gets the maximum number of retained points.</summary>
    /// <example><code>var value = snapshot.Take;</code></example>
    public int Take { get; init; } = 512;
}
