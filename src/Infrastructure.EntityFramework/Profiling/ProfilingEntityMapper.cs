// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.EntityFramework.Profiling;

using BridgingIT.DevKit.Common;

/// <summary>Maps provider-neutral profiling models to durable Entity Framework rows.</summary>
/// <example><code>var model = ProfilingEntityMapper.ToModel(entity);</code></example>
public static partial class ProfilingEntityMapper
{
    /// <summary>Maps a session creation request to a durable active-session row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(request);</code></example>
    public static RuntimeProfilingSessionEntity ToEntity(RuntimeProfilingSessionCreateRequest request) =>
        new()
        {
            Id = request.Identity.Id,
            Key = request.Identity.Key,
            LifecycleKey = EntityFrameworkProfilingStoreConstants.ActiveLifecycleKey,
            Name = NormalizeOptional(request.Name),
            State = RuntimeProfilingSessionState.Running,
            StartedUtc = request.StartedUtc,
            EndsUtc = request.StartedUtc.Add(request.Duration),
            SamplingInterval = request.SamplingInterval,
            Duration = request.Duration,
            Tags = ToSessionTags(request.Identity.Id, request.Tags),
        };

    /// <summary>Maps an imported terminal session to a durable row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(session);</code></example>
    public static RuntimeProfilingSessionEntity ToEntity(RuntimeProfilingSession session) =>
        new()
        {
            Id = session.Identity.Id,
            Key = session.Identity.Key,
            LifecycleKey = session.Identity.Id.ToString("N"),
            Name = NormalizeOptional(session.Name),
            State = session.State,
            StartedUtc = session.StartedUtc,
            EndsUtc = session.EndsUtc,
            CompletedUtc = session.CompletedUtc,
            SamplingInterval = session.SamplingInterval,
            Duration = session.Duration,
            IsPinned = session.IsPinned,
            Note = NormalizeOptional(session.Note),
            Tags = ToSessionTags(session.Identity.Id, session.Tags),
        };

    /// <summary>Maps a durable session row to its provider-neutral model.</summary>
    /// <example><code>var session = ProfilingEntityMapper.ToModel(entity);</code></example>
    public static RuntimeProfilingSession ToModel(RuntimeProfilingSessionEntity entity) =>
        new()
        {
            Identity = new RuntimeProfilingSessionIdentity(entity.Id, entity.Key),
            Name = entity.Name,
            State = entity.State,
            StartedUtc = entity.StartedUtc,
            EndsUtc = entity.EndsUtc,
            CompletedUtc = entity.CompletedUtc,
            SamplingInterval = entity.SamplingInterval,
            Duration = entity.Duration,
            IsPinned = entity.IsPinned,
            Tags = entity.Tags.OrderBy(x => x.Position).Select(x => x.Value).ToArray(),
            Note = entity.Note,
        };

    /// <summary>Maps normalized session tags to ordered durable rows.</summary>
    /// <example><code>var tags = ProfilingEntityMapper.ToSessionTags(sessionId, values);</code></example>
    public static ICollection<RuntimeProfilingSessionTagEntity> ToSessionTags(
        Guid sessionId,
        IEnumerable<string> values
    ) =>
        NormalizeStrings(values)
            .Select(
                (value, index) =>
                    new RuntimeProfilingSessionTagEntity
                    {
                        SessionId = sessionId,
                        Position = index,
                        Value = value,
                    }
            )
            .ToArray();

    /// <summary>Maps a stable profiling node to a durable row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(correlation, node);</code></example>
    public static ProfilingNodeEntity ToEntity(
        RuntimeProfilingNodeCorrelation correlation,
        ProfilingNode node
    ) =>
        new()
        {
            Id = node.Identity.Id,
            NodeId = node.NodeId,
            Key = node.Identity.Key,
            BroadcastNodeIdentity = correlation?.BroadcastNodeIdentity.Trim(),
            ProcessStartedUtc = correlation?.ProcessStartedUtc ?? node.ProcessStartedUtc,
            HostName = node.HostName,
            ExecutionStartedUtc = node.ProcessStartedUtc,
            DisplayName = node.DisplayName,
            ApplicationVersion = node.ApplicationVersion,
            ProcessId = node.ProcessId,
        };

    /// <summary>Maps a durable node row to its provider-neutral model.</summary>
    /// <example><code>var node = ProfilingEntityMapper.ToModel(entity);</code></example>
    public static ProfilingNode ToModel(ProfilingNodeEntity entity) =>
        new()
        {
            Identity = new ProfilingRunIdentity(entity.Id, entity.Key),
            NodeId = entity.NodeId,
            Correlation = entity.BroadcastNodeIdentity is null ? null : new RuntimeProfilingNodeCorrelation(
                entity.BroadcastNodeIdentity,
                new DateTimeOffset(entity.ProcessStartedUtcTicks, TimeSpan.Zero)
            ),
            HostName = entity.HostName,
            ProcessStartedUtc = new DateTimeOffset(entity.ExecutionStartedUtcTicks, TimeSpan.Zero),
            DisplayName = entity.DisplayName,
            ApplicationVersion = entity.ApplicationVersion,
            ProcessId = entity.ProcessId,
        };

    /// <summary>Maps node participation to a durable row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(participation);</code></example>
    public static RuntimeProfilingParticipationEntity ToEntity(RuntimeProfilingNodeParticipation model) =>
        new()
        {
            SessionId = model.SessionId,
            RunId = model.RunId,
            Role = model.Role,
            State = model.State,
            JoinedUtc = model.JoinedUtc,
            CompletedUtc = model.CompletedUtc,
            SuccessfulCaptureCount = model.SuccessfulCaptureCount,
            SkippedCaptureCount = model.SkippedCaptureCount,
            FailedCaptureCount = model.FailedCaptureCount,
            Failure = NormalizeOptional(model.Failure),
        };

    /// <summary>Maps a durable participation row and readable keys to its model.</summary>
    /// <example><code>var participation = ProfilingEntityMapper.ToModel(entity, sessionKey, runKey);</code></example>
    public static RuntimeProfilingNodeParticipation ToModel(
        RuntimeProfilingParticipationEntity entity,
        string sessionKey,
        string runKey
    ) =>
        new()
        {
            SessionId = entity.SessionId,
            SessionKey = sessionKey,
            RunId = entity.RunId,
            RunKey = runKey,
            Role = entity.Role,
            State = entity.State,
            JoinedUtc = new(entity.JoinedUtcTicks, TimeSpan.Zero),
            CompletedUtc = entity.CompletedUtcTicks is long completed ? new DateTimeOffset(completed, TimeSpan.Zero) : null,
            SuccessfulCaptureCount = entity.SuccessfulCaptureCount,
            SkippedCaptureCount = entity.SkippedCaptureCount,
            FailedCaptureCount = entity.FailedCaptureCount,
            Failure = entity.Failure,
        };

    /// <summary>Maps immutable runtime context to a durable row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(runtimeContext);</code></example>
    public static RuntimeProfilingRuntimeContextEntity ToEntity(RuntimeProfilingContext model) =>
        new()
        {
            SessionId = model.SessionId,
            RunId = model.RunId,
            ApplicationName = model.ApplicationName,
            ApplicationVersion = model.ApplicationVersion,
            RuntimeDescription = model.RuntimeDescription,
            RuntimeVersion = model.RuntimeVersion,
            OperatingSystemDescription = model.OperatingSystemDescription,
            OperatingSystemArchitecture = model.OperatingSystemArchitecture,
            ProcessArchitecture = model.ProcessArchitecture,
            ServerGarbageCollection = model.ServerGarbageCollection,
            LogicalProcessorCount = model.LogicalProcessorCount,
            ProcessStartedUtc = model.ProcessStartedUtc,
            DebuggerAttached = model.DebuggerAttached,
        };

    /// <summary>Maps a durable runtime-context row and readable keys to its model.</summary>
    /// <example><code>var context = ProfilingEntityMapper.ToModel(entity, sessionKey, runKey);</code></example>
    public static RuntimeProfilingContext ToModel(
        RuntimeProfilingRuntimeContextEntity entity,
        string sessionKey,
        string runKey
    ) =>
        new()
        {
            SessionId = entity.SessionId,
            SessionKey = sessionKey,
            RunId = entity.RunId,
            RunKey = runKey,
            ApplicationName = entity.ApplicationName,
            ApplicationVersion = entity.ApplicationVersion,
            RuntimeDescription = entity.RuntimeDescription,
            RuntimeVersion = entity.RuntimeVersion,
            OperatingSystemDescription = entity.OperatingSystemDescription,
            OperatingSystemArchitecture = entity.OperatingSystemArchitecture,
            ProcessArchitecture = entity.ProcessArchitecture,
            ServerGarbageCollection = entity.ServerGarbageCollection,
            LogicalProcessorCount = entity.LogicalProcessorCount,
            ProcessStartedUtc = entity.ProcessStartedUtc,
            DebuggerAttached = entity.DebuggerAttached,
        };

    /// <summary>Maps an immutable runtime snapshot to a durable row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(snapshot);</code></example>
    public static RuntimeProfilingSnapshotEntity ToEntity(RuntimeProfilingSnapshot model) =>
        new()
        {
            Id = model.Identity.Id,
            Key = model.Identity.Key,
            SessionId = model.SessionId,
            RunId = model.RunId,
            TimestampUtc = model.TimestampUtc,
            HostName = model.HostName,
            ProcessId = model.ProcessId,
            Sequence = model.Sequence,
            ScheduledElapsed = model.ScheduledElapsed,
            CaptureStartedElapsed = model.CaptureStartedElapsed,
            CaptureDuration = model.CaptureDuration,
            SkippedCaptureCount = model.SkippedCaptureCount,
            FailedCaptureCount = model.FailedCaptureCount,
            CpuUsagePercent = model.CpuUsagePercent,
            ProcessCpuDuration = model.ProcessCpuDuration,
            LogicalProcessorCount = model.LogicalProcessorCount,
            WorkingSetBytes = model.WorkingSetBytes,
            PrivateMemoryBytes = model.PrivateMemoryBytes,
            ManagedMemoryBytes = model.ManagedMemoryBytes,
            TotalPhysicalMemoryBytes = model.TotalPhysicalMemoryBytes,
            AvailablePhysicalMemoryBytes = model.AvailablePhysicalMemoryBytes,
            UsedPhysicalMemoryBytes = model.UsedPhysicalMemoryBytes,
            ManagedHeapSizeBytes = model.ManagedHeapSizeBytes,
            FragmentedBytes = model.FragmentedBytes,
            HeapFragmentationPercent = model.HeapFragmentationPercent,
            MemoryLoadBytes = model.MemoryLoadBytes,
            TotalAvailableMemoryBytes = model.TotalAvailableMemoryBytes,
            HighMemoryLoadThresholdBytes = model.HighMemoryLoadThresholdBytes,
            TotalCommittedBytes = model.TotalCommittedBytes,
            TotalAllocatedBytes = model.TotalAllocatedBytes,
            AllocationRateBytesPerSecond = model.AllocationRateBytesPerSecond,
            MemoryPressurePercent = model.MemoryPressurePercent,
            Gen0CollectionCount = model.Gen0CollectionCount,
            Gen1CollectionCount = model.Gen1CollectionCount,
            Gen2CollectionCount = model.Gen2CollectionCount,
            LatestGcIndex = model.LatestGcIndex,
            LatestGcGeneration = model.LatestGcGeneration,
            LatestGcManagedHeapBytes = model.LatestGcManagedHeapBytes,
            LatestGcLargeObjectHeapBytes = model.LatestGcLargeObjectHeapBytes,
            LatestGcCompacting = model.LatestGcCompacting,
            LatestGcConcurrent = model.LatestGcConcurrent,
            LatestGen2GcIndex = model.LatestGen2GcIndex,
            LatestGen2ManagedHeapBytes = model.LatestGen2ManagedHeapBytes,
            LatestGen2LargeObjectHeapBytes = model.LatestGen2LargeObjectHeapBytes,
            LatestGen2GcCompacting = model.LatestGen2GcCompacting,
            LatestGen2GcConcurrent = model.LatestGen2GcConcurrent,
            CumulativeGcPauseDuration = model.CumulativeGcPauseDuration,
            GcPausePercent = model.GcPausePercent,
            PinnedObjectCount = model.PinnedObjectCount,
            FinalizationPendingCount = model.FinalizationPendingCount,
            LargeObjectHeapBytes = model.LargeObjectHeapBytes,
            LargeObjectHeapFragmentedBytes = model.LargeObjectHeapFragmentedBytes,
            LargeObjectHeapFragmentationPercent = model.LargeObjectHeapFragmentationPercent,
            ServerGarbageCollection = model.ServerGarbageCollection,
            GarbageCollectionLatencyMode = model.GarbageCollectionLatencyMode,
            ProcessHandleCount = model.ProcessHandleCount,
            ProcessThreadCount = model.ProcessThreadCount,
            ThreadPoolThreadCount = model.ThreadPoolThreadCount,
            ThreadPoolCompletedWorkItemCount = model.ThreadPoolCompletedWorkItemCount,
            ThreadPoolPendingWorkItemCount = model.ThreadPoolPendingWorkItemCount,
            ThreadPoolAvailableWorkerThreadCount = model.ThreadPoolAvailableWorkerThreadCount,
            ThreadPoolAvailableCompletionPortThreadCount =
                model.ThreadPoolAvailableCompletionPortThreadCount,
            ActiveTcpConnectionCount = model.ActiveTcpConnectionCount,
            TcpListenerCount = model.TcpListenerCount,
            UdpListenerCount = model.UdpListenerCount,
            TotalUsedSocketCount = model.TotalUsedSocketCount,
        };

    /// <summary>Maps a durable snapshot row and readable keys to its model.</summary>
    /// <example><code>var snapshot = ProfilingEntityMapper.ToModel(entity, sessionKey, runKey);</code></example>
    public static RuntimeProfilingSnapshot ToModel(
        RuntimeProfilingSnapshotEntity entity,
        string sessionKey,
        string runKey
    ) =>
        new()
        {
            Identity = new RuntimeProfilingSnapshotIdentity(entity.Id, entity.Key),
            SessionId = entity.SessionId,
            SessionKey = sessionKey,
            RunId = entity.RunId,
            RunKey = runKey,
            TimestampUtc = new(entity.TimestampUtcTicks, TimeSpan.Zero),
            HostName = entity.HostName,
            ProcessId = entity.ProcessId,
            Sequence = entity.Sequence,
            ScheduledElapsed = entity.ScheduledElapsed,
            CaptureStartedElapsed = entity.CaptureStartedElapsed,
            CaptureDuration = entity.CaptureDuration,
            SkippedCaptureCount = entity.SkippedCaptureCount,
            FailedCaptureCount = entity.FailedCaptureCount,
            CpuUsagePercent = entity.CpuUsagePercent,
            ProcessCpuDuration = entity.ProcessCpuDuration,
            LogicalProcessorCount = entity.LogicalProcessorCount,
            WorkingSetBytes = entity.WorkingSetBytes,
            PrivateMemoryBytes = entity.PrivateMemoryBytes,
            ManagedMemoryBytes = entity.ManagedMemoryBytes,
            TotalPhysicalMemoryBytes = entity.TotalPhysicalMemoryBytes,
            AvailablePhysicalMemoryBytes = entity.AvailablePhysicalMemoryBytes,
            UsedPhysicalMemoryBytes = entity.UsedPhysicalMemoryBytes,
            ManagedHeapSizeBytes = entity.ManagedHeapSizeBytes,
            FragmentedBytes = entity.FragmentedBytes,
            HeapFragmentationPercent = entity.HeapFragmentationPercent,
            MemoryLoadBytes = entity.MemoryLoadBytes,
            TotalAvailableMemoryBytes = entity.TotalAvailableMemoryBytes,
            HighMemoryLoadThresholdBytes = entity.HighMemoryLoadThresholdBytes,
            TotalCommittedBytes = entity.TotalCommittedBytes,
            TotalAllocatedBytes = entity.TotalAllocatedBytes,
            AllocationRateBytesPerSecond = entity.AllocationRateBytesPerSecond,
            MemoryPressurePercent = entity.MemoryPressurePercent,
            Gen0CollectionCount = entity.Gen0CollectionCount,
            Gen1CollectionCount = entity.Gen1CollectionCount,
            Gen2CollectionCount = entity.Gen2CollectionCount,
            LatestGcIndex = entity.LatestGcIndex,
            LatestGcGeneration = entity.LatestGcGeneration,
            LatestGcManagedHeapBytes = entity.LatestGcManagedHeapBytes,
            LatestGcLargeObjectHeapBytes = entity.LatestGcLargeObjectHeapBytes,
            LatestGcCompacting = entity.LatestGcCompacting,
            LatestGcConcurrent = entity.LatestGcConcurrent,
            LatestGen2GcIndex = entity.LatestGen2GcIndex,
            LatestGen2ManagedHeapBytes = entity.LatestGen2ManagedHeapBytes,
            LatestGen2LargeObjectHeapBytes = entity.LatestGen2LargeObjectHeapBytes,
            LatestGen2GcCompacting = entity.LatestGen2GcCompacting,
            LatestGen2GcConcurrent = entity.LatestGen2GcConcurrent,
            CumulativeGcPauseDuration = entity.CumulativeGcPauseDuration,
            GcPausePercent = entity.GcPausePercent,
            PinnedObjectCount = entity.PinnedObjectCount,
            FinalizationPendingCount = entity.FinalizationPendingCount,
            LargeObjectHeapBytes = entity.LargeObjectHeapBytes,
            LargeObjectHeapFragmentedBytes = entity.LargeObjectHeapFragmentedBytes,
            LargeObjectHeapFragmentationPercent = entity.LargeObjectHeapFragmentationPercent,
            ServerGarbageCollection = entity.ServerGarbageCollection,
            GarbageCollectionLatencyMode = entity.GarbageCollectionLatencyMode,
            ProcessHandleCount = entity.ProcessHandleCount,
            ProcessThreadCount = entity.ProcessThreadCount,
            ThreadPoolThreadCount = entity.ThreadPoolThreadCount,
            ThreadPoolCompletedWorkItemCount = entity.ThreadPoolCompletedWorkItemCount,
            ThreadPoolPendingWorkItemCount = entity.ThreadPoolPendingWorkItemCount,
            ThreadPoolAvailableWorkerThreadCount = entity.ThreadPoolAvailableWorkerThreadCount,
            ThreadPoolAvailableCompletionPortThreadCount =
                entity.ThreadPoolAvailableCompletionPortThreadCount,
            ActiveTcpConnectionCount = entity.ActiveTcpConnectionCount,
            TcpListenerCount = entity.TcpListenerCount,
            UdpListenerCount = entity.UdpListenerCount,
            TotalUsedSocketCount = entity.TotalUsedSocketCount,
        };

    /// <summary>Maps an instantaneous marker to its owned document.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(marker);</code></example>
    public static ProfilingMarkerEntity ToEntity(ProfilingMarker model) => new()
    {
        Id = model.Id, SessionId = model.SessionId, RunId = model.RunId,
        Scope = model.Scope, Kind = model.Kind, Name = model.Name, TimestampUtc = model.TimestampUtc
    };

    /// <summary>Maps an owned marker to its scoped public record.</summary>
    /// <example><code>var marker = ProfilingEntityMapper.ToModel(entity, sessionKey, runKey);</code></example>
    public static ProfilingMarker ToModel(ProfilingMarkerEntity entity, string sessionKey, string runKey = null) => new()
    {
        Id = entity.Id, SessionId = entity.SessionId, RunId = entity.RunId,
        SessionKey = sessionKey, RunKey = runKey, Scope = entity.Scope,
        Kind = entity.Kind, Name = entity.Name, TimestampUtc = entity.TimestampUtc
    };

    /// <summary>Maps a measured segment to a durable row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(segment);</code></example>
    public static RuntimeProfilingSegmentEntity ToEntity(ProfilingSegment model) =>
        new()
        {
            Id = model.Id,
            SessionId = model.SessionId,
            RunId = model.RunId,
            Name = model.Name,
            StartedUtc = model.StartedUtc,
            EndedUtc = model.EndedUtc,
            Elapsed = model.Elapsed,
            Outcome = model.Outcome,
            ExceptionType = model.ExceptionType,
            ExceptionMessage = model.ExceptionMessage,
            Note = model.Note,
            CorrelationId = model.CorrelationId,
            ParentSegmentId = model.ParentSegmentId,
            CollectionEndedBeforeOperation = model.CollectionEndedBeforeOperation,
            Tags = ToSegmentTags(model.Id, model.Tags),
        };

    /// <summary>Maps a durable segment row and readable keys to its model.</summary>
    /// <example><code>var segment = ProfilingEntityMapper.ToModel(entity, sessionKey, runKey);</code></example>
    public static ProfilingSegment ToModel(
        RuntimeProfilingSegmentEntity entity,
        string sessionKey,
        string runKey
    ) =>
        new()
        {
            Id = entity.Id,
            SessionId = entity.SessionId,
            SessionKey = sessionKey,
            RunId = entity.RunId,
            RunKey = runKey,
            Name = entity.Name,
            StartedUtc = entity.StartedUtc,
            EndedUtc = entity.EndedUtc,
            Elapsed = entity.Elapsed,
            Outcome = entity.Outcome,
            ExceptionType = entity.ExceptionType,
            ExceptionMessage = entity.ExceptionMessage,
            Tags = entity.Tags.OrderBy(x => x.Position).Select(x => x.Value).ToArray(),
            Note = entity.Note,
            CorrelationId = entity.CorrelationId,
            ParentSegmentId = entity.ParentSegmentId,
            CollectionEndedBeforeOperation = entity.CollectionEndedBeforeOperation,
        };

    /// <summary>Maps normalized segment tags to ordered durable rows.</summary>
    /// <example><code>var tags = ProfilingEntityMapper.ToSegmentTags(segmentId, values);</code></example>
    public static ICollection<RuntimeProfilingSegmentTagEntity> ToSegmentTags(
        Guid segmentId,
        IEnumerable<string> values
    ) =>
        NormalizeStrings(values)
            .Select(
                (value, index) =>
                    new RuntimeProfilingSegmentTagEntity
                    {
                        SegmentId = segmentId,
                        Position = index,
                        Value = value,
                    }
            )
            .ToArray();

    /// <summary>Maps an immutable custom metric observation to a durable row.</summary>
    /// <example><code>var entity = ProfilingEntityMapper.ToEntity(observation);</code></example>
    public static RuntimeProfilingMetricObservationEntity ToEntity(ProfilingMetricObservation model) =>
        new()
        {
            Id = model.Id,
            SessionId = model.SessionId,
            RunId = model.RunId,
            SegmentId = model.SegmentId,
            MetricIdentifier = model.MetricIdentifier,
            Kind = model.Kind,
            Value = model.Value,
            Unit = model.Unit,
            TimestampUtc = model.TimestampUtc,
        };

    /// <summary>Maps a durable metric-observation row and readable keys to its model.</summary>
    /// <example><code>var observation = ProfilingEntityMapper.ToModel(entity, sessionKey, runKey);</code></example>
    public static ProfilingMetricObservation ToModel(
        RuntimeProfilingMetricObservationEntity entity,
        string sessionKey,
        string runKey
    ) =>
        new()
        {
            Id = entity.Id,
            SessionId = entity.SessionId,
            SessionKey = sessionKey,
            RunId = entity.RunId,
            RunKey = runKey,
            SegmentId = entity.SegmentId,
            MetricIdentifier = entity.MetricIdentifier,
            Kind = entity.Kind,
            Value = entity.Value,
            Unit = entity.Unit,
            TimestampUtc = entity.TimestampUtc,
        };

    private static string NormalizeOptional(string value) =>
        string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string[] NormalizeStrings(IEnumerable<string> values) =>
        values?.Where(x => !string.IsNullOrWhiteSpace(x)).Select(x => x.Trim()).ToArray() ?? [];
}

/// <summary>Defines durable profiling store coordination constants.</summary>
/// <example><code>var key = EntityFrameworkProfilingStoreConstants.ActiveLifecycleKey;</code></example>
public static class EntityFrameworkProfilingStoreConstants
{
    /// <summary>Gets the unique lifecycle key used by the active session.</summary>
    /// <example><code>entity.LifecycleKey = EntityFrameworkProfilingStoreConstants.ActiveLifecycleKey;</code></example>
    public const string ActiveLifecycleKey = "active";
}
