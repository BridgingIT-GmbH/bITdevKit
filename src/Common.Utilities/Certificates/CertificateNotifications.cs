// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography;
using System.Text;
using BridgingIT.DevKit.Common.Utilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;

/// <summary>Arms local change notifications only for names that have started a first check.</summary>
/// <example><code>certificates.Add("partner", b => b.FromFile(path).ReloadOnChange());</code></example>
public sealed partial class CertificateProvider
{
    private void ObserveChanges(Entry entry)
    {
        var settings = entry.Settings;
        if (settings.error != null || settings.source.Kind == "Memory") { return; }

        try
        {
            if (settings.source.Kind == "Secrets" || settings.password.Secret != null)
            {
                var signals = this.services.GetService<ISecretChangeSource>();
                if (signals != null)
                {
                    void Changed(string key)
                    {
                        if (settings.automatic && (settings.source.Kind == "Secrets" &&
                            string.Equals(settings.source.Input, key, StringComparison.OrdinalIgnoreCase)
                            || string.Equals(settings.password.Secret, key, StringComparison.OrdinalIgnoreCase)))
                        {
                            this.Schedule(entry);
                        }
                    }

                    void Ready() => this.Schedule(entry, true);
                    signals.Changed += Changed;
                    signals.Ready += Ready;
                    this.Track(entry, new Subscription(() =>
                    {
                        signals.Changed -= Changed;
                        signals.Ready -= Ready;
                    }));
                }
            }

            if (!settings.automatic) { return; }

            if (settings.changeToken != null)
            {
                this.Track(entry, ChangeToken.OnChange(settings.changeToken, () => this.Schedule(entry)));
            }

            if (settings.configuration != null && (settings.source.Kind == "Configuration" || settings.password.Key != null))
            {
                var current = Values(settings);
                this.Track(entry, ChangeToken.OnChange(settings.configuration.GetReloadToken, () =>
                {
                    try
                    {
                        var next = Values(settings);
                        if (next == current) { return; }

                        current = next;
                        this.Schedule(entry);
                    }
                    catch (Exception)
                    {
                        this.Log(LogLevel.Warning, settings, "check", "Unavailable", "NotificationFailure");
                    }
                }));
            }

            if (settings.source.Kind is "File" or "PemFile")
            {
                var debouncer = new Debouncer(settings.debounce, () =>
                {
                    this.Schedule(entry);
                    return Task.CompletedTask;
                });
                this.Track(entry, debouncer);
                void OnChange(object sender, FileSystemEventArgs args)
                {
                    lock (entry.Gate)
                    {
                        if (!this.stopped.IsCancellationRequested) { _ = debouncer.DebounceAsync(); }
                    }
                }

                foreach (var path in new[] { settings.source.Input, settings.source.KeyPath }.Where(x => !string.IsNullOrEmpty(x)).Distinct())
                {
                    var fullPath = Path.GetFullPath(path);
                    var watcher = new FileSystemWatcher(Path.GetDirectoryName(fullPath), Path.GetFileName(fullPath));
                    this.Track(entry, watcher);
                    watcher.Created += OnChange;
                    watcher.Changed += OnChange;
                    watcher.Deleted += OnChange;
                    watcher.Renamed += OnChange;
                    watcher.EnableRaisingEvents = true;
                }
            }
        }
        catch (Exception)
        {
            this.Log(LogLevel.Warning, settings, "subscribe", "Unavailable", "NotificationFailure");
        }
    }

    private static (string Material, string Password) Values(CertificateBuilder settings)
    {
        string Hash(string key)
        {
            if (key == null || settings.configuration[key] is not { } value) { return null; }

            var data = Encoding.UTF8.GetBytes(value);
            try { return Convert.ToHexString(SHA256.HashData(data)); }
            finally { CryptographicOperations.ZeroMemory(data); }
        }

        return (Hash(settings.source.Kind == "Configuration" ? settings.source.Input : null), Hash(settings.password.Key));
    }

    private void Schedule(Entry entry, bool ready = false)
    {
        lock (entry.Gate)
        {
            if (this.stopped.IsCancellationRequested || entry.LastAttempt?.ErrorCode == "CircularDependency") { return; }

            if (entry.InFlight != null)
            {
                if (ready) { entry.Ready = true; }
                else { entry.RefreshPending = true; }

                return;
            }

            if (ready && entry.LastAttempt?.ErrorCode != "SecretsNotReady") { return; }

            entry.NextCheck = this.time.GetUtcNow();
        }

        this.wake.Writer.TryWrite(true);
    }

    private void Track(Entry entry, IDisposable subscription)
    {
        lock (entry.Gate)
        {
            if (!this.stopped.IsCancellationRequested)
            {
                entry.Subscriptions.Add(subscription);
                return;
            }
        }

        this.Unsubscribe(entry, subscription);
    }

    private void Unsubscribe(Entry entry, IDisposable subscription)
    {
        try { subscription.Dispose(); }
        catch (Exception) { this.Log(LogLevel.Warning, entry.Settings, "unsubscribe", "Failed", "NotificationFailure"); }
    }

    private sealed class Subscription(Action unsubscribe) : IDisposable
    {
        public void Dispose() => unsubscribe();
    }
}
