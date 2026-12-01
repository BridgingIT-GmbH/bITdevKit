// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Application.UnitTests.Storage;

/// <summary>Waits for the worker lifecycle to reach its admission point.</summary>
/// <example><code>await StorageMaintenanceTestHost.WaitUntilAsync(() =&gt; worker.GetStatus().IsRunning);</code></example>
public static class StorageMaintenanceTestHost
{
    /// <summary>Bounds waits for worker state changes independently of a fake scheduling clock.</summary>
    /// <example><code>await StorageMaintenanceTestHost.WaitUntilAsync(() =&gt; worker.GetStatus().IsRunning);</code></example>
    public static async Task WaitUntilAsync(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
        {
            await Task.Delay(1, timeout.Token);
        }
    }

    /// <summary>Awaits the successful admission and bounded completion of a typed request.</summary>
    /// <example><code>var result = await StorageMaintenanceTestHost.CompleteAsync(queue.EnqueueRetentionSweep());</code></example>
    public static Task<Result<T>> CompleteAsync<T>(Result<BackgroundWorkReceipt<T>> admission)
    {
        admission.IsSuccess.ShouldBeTrue(string.Join(Environment.NewLine, admission.Errors.Select(error => error.Message)));
        return admission.Value.Completion.WaitAsync(TimeSpan.FromSeconds(10));
    }
}
