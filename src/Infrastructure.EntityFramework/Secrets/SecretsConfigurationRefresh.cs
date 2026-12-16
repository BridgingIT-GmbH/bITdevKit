// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Hosting;

/// <summary>Coordinates initialization, atomic configuration publication and optional polling for one host.</summary>
/// <example><code>ef.WithConfigurationProvider(p => p.ReloadEvery(TimeSpan.FromMinutes(5)));</code></example>
public sealed class SecretsConfigurationRefresh<TDbContext>(
    EntityFrameworkSecretsBuilder settings,
    EntityFrameworkSecretsProvider<TDbContext> repository,
    SecretsDatabaseGate<TDbContext> gate,
    ManagedSecretStore store,
    SecretChanges changes,
    SecretTelemetry telemetry,
    TimeProvider clock,
    ILogger<SecretsConfigurationRefresh<TDbContext>> logger) : BackgroundService, ISecretConfigurationRefresh
    where TDbContext : DbContext, ISecretsContext
{
    private const int PageSize = 100;
    private readonly TaskCompletionSource initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly SemaphoreSlim publication = new(1, 1);
    private volatile bool attached;
    private int started;

    private bool Selected => store?.Repository == repository && store.Encryption.CheckReady().IsSuccess;

    /// <summary>Rechecks just the changed path and its possible aliases after a successful local commit.</summary>
    /// <example><code>await refresh.RefreshPathsAsync("Shipping--ApiKey", token);</code></example>
    public Task<Result> RefreshPathsAsync(string name, CancellationToken cancellationToken)
    {
        if (!this.Selected || !this.attached || !gate.TryEnter() ||
            settings.Import.Prefix is { } prefix && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return Task.FromResult(Result.Success());
        }

        return this.PublishAsync(repository, EntityFrameworkSecretsProvider<TDbContext>.MapPath(SecretNames.Normalize(name)),
            true, cancellationToken);
    }

    /// <summary>Starts the unseeded path or awaits the startup task before polling.</summary>
    /// <example><code>await host.StartAsync();</code></example>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!this.Selected)
        {
            return;
        }

        if (settings.Seeds.Count == 0)
        {
            await this.InitializeAsync(stoppingToken).ConfigureAwait(false);
        }

        if (settings.Import.Interval is not { } interval)
        {
            return;
        }

        await this.initialized.Task.WaitAsync(stoppingToken).ConfigureAwait(false);
        using var timer = new PeriodicTimer(interval, clock);
        while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false))
        {
            await gate.WaitAsync(stoppingToken).ConfigureAwait(false);
            await this.PublishAsync(repository, null, true, stoppingToken).ConfigureAwait(false);
        }
    }

    internal async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (!this.Selected || Interlocked.Exchange(ref this.started, 1) != 0)
        {
            return;
        }

        var startup = repository.ForInitialization();
        var seeds = new ManagedSecretStore(startup, store.Options, store.Encryption.ForRepository(startup), clock, telemetry);
        if (settings.Source is { } source)
        {
            source.Attach(clock, () => this.initialized.Task.IsCompletedSuccessfully && gate.TryEnter(),
                () => this.PublishAsync(repository, null, false, cancellationToken), this.Notify);
            this.attached = true;
        }

        while (true)
        {
            await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
            if ((await startup.CheckHealthAsync(cancellationToken).ConfigureAwait(false)).IsFailure)
            {
                logger.LogWarning("[Secrets] metadata schema unavailable, deferring initialization");
                await Task.Delay(TimeSpan.FromSeconds(1), clock, cancellationToken).ConfigureAwait(false);
                continue;
            }

            var interrupted = false;
            foreach (var seed in settings.Seeds)
            {
                await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                var outcome = await this.SeedAsync(seeds, seed, cancellationToken).ConfigureAwait(false);
                if (SecretFailure.Code(outcome) == "SecretsNotReady")
                {
                    interrupted = true;
                    break;
                }

                if (outcome.IsFailure)
                {
                    logger.LogWarning("[Secrets] development seed failed (reason={Reason})", SecretFailure.Code(outcome));
                    telemetry.RecordOperation("seed", outcome);
                }
            }

            if (interrupted || !gate.CanInitialize() || settings.Seeds.Count != 0 &&
                (await startup.CheckHealthAsync(cancellationToken).ConfigureAwait(false)).IsFailure)
            {
                continue;
            }

            if (settings.Source is not null)
            {
                await this.PublishAsync(startup, null, false, cancellationToken).ConfigureAwait(false);
            }

            if (gate.CanInitialize())
            {
                break;
            }
        }

        gate.CompleteSeeding();
        this.initialized.TrySetResult();
        this.Notify();
        changes.NotifyReady();
    }

    private async Task<Result> SeedAsync(ManagedSecretStore seeds, SecretRecord seed, CancellationToken token)
    {
        if (seed is null || !SecretNames.IsValid(seed.Info.Name))
        {
            return SecretFailure.Of("SecretInvalidValue");
        }

        var current = await seeds.GetInfoAsync(seed.Info.Name, token).ConfigureAwait(false);
        if (current.IsSuccess)
        {
            return Result.Success();
        }

        return SecretFailure.Code(current) == "SecretMissing"
            ? await seeds.SeedAsync(seed, token).ConfigureAwait(false)
            : current.Unwrap();
    }

    private async Task<Result> PublishAsync(EntityFrameworkSecretsProvider<TDbContext> reader, string path,
        bool notify, CancellationToken cancellationToken)
    {
        await this.publication.WaitAsync(cancellationToken).ConfigureAwait(false);
        Result outcome;
        try
        {
            var encryption = reader == repository ? store.Encryption : store.Encryption.ForRepository(reader);
            var values = new List<(string Path, string Text, DateTimeOffset? ExpiresAt)>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var now = clock.GetUtcNow();
            string after = null;
            do
            {
                var page = await reader.ReadConfigurationPageAsync(settings.Import.Prefix, path, after, now,
                    PageSize, cancellationToken).ConfigureAwait(false);
                if (page.IsFailure)
                {
                    throw new InvalidDataException();
                }

                var pinned = await encryption.PinReadBatchAsync(page.Value, cancellationToken).ConfigureAwait(false);
                if (pinned.IsFailure)
                {
                    throw new InvalidDataException();
                }

                using var batchKey = pinned.Value;
                foreach (var item in page.Value)
                {
                    var key = EntityFrameworkSecretsProvider<TDbContext>.MapPath(item.Info.Name);
                    if (key.Split(':').Any(string.IsNullOrEmpty))
                    {
                        logger.LogWarning("[Secrets] ignored configuration path with an empty segment");
                        continue;
                    }

                    if (!seen.Add(key))
                    {
                        logger.LogError("[Secrets] ambiguous configuration path omitted");
                    }

                    var decoded = await encryption.DecodeAsync(item, false, cancellationToken, batchKey).ConfigureAwait(false);
                    if (decoded.IsFailure)
                    {
                        throw new InvalidDataException();
                    }

                    values.Add((key, decoded.Value.RevealText(), item.Info.ExpiresAt));
                }

                after = page.Value.Count == PageSize ? SecretNames.Normalize(page.Value[^1].Info.Name) : null;
            }
            while (after is not null);

            settings.Source.Publish(path, values);
            outcome = Result.Success();
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            settings.Source.Publish(path, []);
            logger.LogError("[Secrets] configuration publication failed, affected paths withdrawn");
            outcome = SecretFailure.Of("SecretUnavailable");
        }
        finally
        {
            this.publication.Release();
        }

        if (notify)
        {
            this.Notify();
        }

        return outcome;
    }

    private void Notify()
    {
        try
        {
            settings.Source?.Notify();
        }
        catch (Exception)
        {
            logger.LogWarning("[Secrets] a configuration subscriber failed during publication");
        }
    }
}
