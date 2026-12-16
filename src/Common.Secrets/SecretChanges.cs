namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>Updates affected configuration paths after committed mutations.</summary>
/// <example><code>services.AddSingleton&lt;ISecretConfigurationRefresh, StorePublisher&gt;();</code></example>
public interface ISecretConfigurationRefresh
{
    /// <summary>Refreshes any paths mapped to the affected key.</summary>
    /// <example><code>await publisher.RefreshPathsAsync("shipping", token);</code></example>
    Task<Result> RefreshPathsAsync(string name, CancellationToken cancellationToken);
}

/// <summary>Orders local cache eviction, configuration publication and certificate notification.</summary>
/// <example><code>changes.Changed += name => queue.Enqueue(name);</code></example>
public sealed class SecretChanges(IServiceProvider services, ILogger<SecretChanges> logger) : ISecretChangeSource
{
    /// <summary>Schedules local consumers after a successful change.</summary>
    /// <example><code>changes.Changed += ScheduleCheck;</code></example>
    public event Action<string> Changed;

    /// <summary>Signals the end of deferred store initialization.</summary>
    /// <example><code>changes.Ready += RetryPending;</code></example>
    public event Action Ready;

    /// <summary>Wakes dependent registrations after initial configuration publication.</summary>
    /// <example><code>changes.NotifyReady();</code></example>
    public void NotifyReady()
    {
        foreach (var callback in Delegate.EnumerateInvocationList(this.Ready))
        {
            this.Notify(callback);
        }
    }

    /// <summary>Applies local effects after commit. Publication errors never roll back the completed operation.</summary>
    /// <example><code>await changes.OnCommittedAsync("shipping");</code></example>
    public async Task OnCommittedAsync(string name)
    {
        services.GetRequiredService<SecretCache>().Invalidate(name);
        try
        {
            foreach (var publisher in services.GetServices<ISecretConfigurationRefresh>())
            {
                if (!(await publisher.RefreshPathsAsync(name, CancellationToken.None)).IsSuccess)
                {
                    logger.LogWarning("[Secrets] configuration publication failed after commit (name={SecretName})", name);
                }
            }
        }
        catch (Exception)
        {
            logger.LogWarning("[Secrets] configuration publication failed after commit (name={SecretName})", name);
        }

        foreach (var callback in Delegate.EnumerateInvocationList(this.Changed))
        {
            this.Notify(() => callback(name));
        }
    }

    private void Notify(Action callback)
    {
        try
        {
            callback();
        }
        catch (Exception)
        {
            logger.LogWarning("[Secrets] a local consumer could not schedule its refresh");
        }
    }
}
