namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

/// <summary>Implements host-scoped local sources with no fallback to another source.</summary>
/// <example><code>services.AddSecrets(s => s.WithFiles("/run/credentials"));</code></example>
public static class LocalSecretSources
{
    internal static ISecretStore Configuration(IConfigurationSection section)
    {
        ArgumentNullException.ThrowIfNull(section);
        return new LocalStore(() => section.GetChildren().Select(child => new SecretInfo(child.Key)),
            (info, _) => Text(info.Name, section[info.Name]));
    }

    internal static ISecretStore Environment(string prefix)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);
        return new LocalStore(() => System.Environment.GetEnvironmentVariables().Keys.OfType<string>()
            .Where(name => name.StartsWith(prefix, StringComparison.Ordinal))
            .Select(name => new SecretInfo(name[prefix.Length..])),
            (info, _) => Text(info.Name, System.Environment.GetEnvironmentVariable(prefix + info.Name)));
    }

    internal static ISecretStore Files(string directory, bool binary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        var root = Path.GetFullPath(directory);
        return new LocalStore(() => Directory.EnumerateFiles(root).Select(path =>
            new SecretInfo(Path.GetFileName(path), IsBinary: binary, ContentType: binary ? "application/octet-stream" : null)),
            async (info, token) =>
            {
                var path = Path.Combine(root, info.Name);
                if (Path.GetFileName(path) != info.Name || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                {
                    return SecretFailure.Of<SecretRecord>("SecretDenied");
                }

                return Result<SecretRecord>.Success(new(info, await File.ReadAllBytesAsync(path, token)));
            }, () => Directory.Exists(root) && !File.GetAttributes(root).HasFlag(FileAttributes.ReparsePoint));
    }

    internal static ISecretStore Memory(IServiceProvider services, IEnumerable<SecretRecord> values, ManagedSecretsOptions options) =>
        new MemoryStore(services, values, options);

    internal static ISecretStore Factory(IServiceProvider services, Func<IServiceProvider, string, CancellationToken, Task<Result<SecretRecord>>> read,
        Func<IServiceProvider, CancellationToken, Task<Result>> probe) => new FactoryStore(services, read, probe);

    private static Task<Result<SecretRecord>> Text(string name, string value) =>
        Task.FromResult(value == null ? SecretFailure.Of<SecretRecord>("SecretMissing") : Result<SecretRecord>.Success(SecretRecord.FromText(name, value)));

    private sealed class FactoryStore(IServiceProvider services, Func<IServiceProvider, string, CancellationToken, Task<Result<SecretRecord>>> read,
        Func<IServiceProvider, CancellationToken, Task<Result>> probe) : ISecretStore
    {
        public SecretCapabilities Capabilities => new(Probe: probe != null);

        public async Task<Result<SecretRecord>> ReadAsync(string name, CancellationToken cancellationToken)
        {
            await using var scope = services.CreateAsyncScope();
            return await read(scope.ServiceProvider, name, cancellationToken);
        }

        public Task<Result> CheckHealthAsync(CancellationToken cancellationToken) =>
            probe?.Invoke(services, cancellationToken) ?? Task.FromResult(SecretFailure.Of("SecretUnsupported"));
    }

    private class LocalStore(Func<IEnumerable<SecretInfo>> enumerate,
        Func<SecretInfo, CancellationToken, Task<Result<SecretRecord>>> read, Func<bool> available = null) : ISecretStore
    {
        private readonly string scope = Guid.NewGuid().ToString("N");

        public virtual SecretCapabilities Capabilities => new(List: true);

        public Task<Result> CheckHealthAsync(CancellationToken cancellationToken) =>
            Task.FromResult(available?.Invoke() == false ? SecretFailure.Of("SecretUnavailable") : Result.Success());

        public virtual async Task<Result<SecretRecord>> ReadAsync(string name, CancellationToken cancellationToken)
        {
            var result = await this.GetInfoAsync(name, cancellationToken);
            return result.IsSuccess ? await read(result.Value, cancellationToken) : Result<SecretRecord>.Failure(result);
        }

        public virtual Task<Result<SecretInfo>> GetInfoAsync(string name, CancellationToken cancellationToken)
        {
            if (available?.Invoke() == false)
            {
                return Task.FromResult(SecretFailure.Of<SecretInfo>("SecretUnavailable"));
            }

            var matches = this.Keys().Where(item => string.Equals(item.Name, name, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            return Task.FromResult(matches.Length switch
            {
                1 => Result<SecretInfo>.Success(matches[0]),
                0 => SecretFailure.Of<SecretInfo>("SecretMissing"),
                _ => SecretFailure.Of<SecretInfo>("SecretConflict")
            });
        }

        /// <inheritdoc />
        /// <example><code>var page = await store.ListAsync(new(), token);</code></example>
        public virtual Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken)
        {
            if (available?.Invoke() == false)
            {
                return Task.FromResult(SecretFailure.Of<SecretPage>("SecretUnavailable"));
            }

            var prefix = query.Prefix ?? "";
            var cursor = $"{this.scope}:{prefix.Length}:{prefix}:";
            var last = "";
            if (query.ContinuationToken != null)
            {
                if (!query.ContinuationToken.StartsWith(cursor, StringComparison.Ordinal))
                {
                    return Task.FromResult(SecretFailure.Of<SecretPage>("SecretInvalidCursor"));
                }

                last = query.ContinuationToken[cursor.Length..];
            }

            var comparer = StringComparer.OrdinalIgnoreCase;
            var rows = this.Keys().Where(item => item.Name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                && comparer.Compare(item.Name, last) > 0).OrderBy(item => item.Name, comparer).Take(query.PageSize + 1).ToList();
            if (rows.Select(item => item.Name).Distinct(comparer).Count() != rows.Count)
            {
                return Task.FromResult(SecretFailure.Of<SecretPage>("SecretConflict"));
            }

            var more = rows.Count > query.PageSize;
            if (more)
            {
                rows.RemoveAt(query.PageSize);
            }

            return Task.FromResult(Result<SecretPage>.Success(new(rows, more ? cursor + rows[^1].Name : null)));
        }

        protected virtual IEnumerable<SecretInfo> Keys() => enumerate().Where(item => SecretNames.IsValid(item.Name));
    }

    /// <summary>Keeps only the current payload per name and protects it with the host's selected policy.</summary>
    /// <example><code>services.AddSecrets(s => s.WithInMemory(memory => memory.WithEncryption()));</code></example>
    private sealed class MemoryStore : LocalStore, ISecretStore, ISecretEncryptionStore
    {
        private readonly Lock sync = new();
        private readonly SecretTelemetry telemetry;
        private readonly TimeProvider clock;
        private Dictionary<string, StoredSecret> items = new(StringComparer.OrdinalIgnoreCase);
        private SecretRecord[] pending;

        /// <summary>Snapshots test data without acquiring a certificate during registration.</summary>
        /// <example><code>var store = new MemoryStore(services, values, options);</code></example>
        public MemoryStore(IServiceProvider services, IEnumerable<SecretRecord> values, ManagedSecretsOptions options)
            : base(null, null)
        {
            this.Encryption = new SecretEncryption(services, options, "InMemory",
                options.CertificateName == null ? null : new InMemorySecretKeyRepository(), warnOnPlaintext: false);
            this.telemetry = services.GetRequiredService<SecretTelemetry>();
            this.clock = services.GetRequiredService<TimeProvider>();
            var seeds = values.ToDictionary(value => value.Info.Name, StringComparer.OrdinalIgnoreCase);
            if (seeds.Keys.Any(name => !SecretNames.IsValid(name)))
            {
                throw new ArgumentException("Invalid logical name.", nameof(values));
            }

            if (seeds.Count != 0)
            {
                this.pending = seeds.Values.ToArray();
            }
        }

        /// <inheritdoc />
        /// <example><code>var canCreate = store.Capabilities.ConditionalCreate;</code></example>
        public override SecretCapabilities Capabilities => new(List: true, Write: true, ConditionalCreate: true);

        /// <inheritdoc />
        /// <example><code>var enabled = store.Encryption.Enabled;</code></example>
        public SecretEncryption Encryption { get; }

        /// <inheritdoc />
        /// <example><code>var ready = store.CheckReady();</code></example>
        public Result CheckReady() => this.Encryption.CheckReady();

        /// <inheritdoc />
        /// <example><code>var value = await store.ReadAsync("shipping", token);</code></example>
        public override async Task<Result<SecretRecord>> ReadAsync(string name, CancellationToken cancellationToken)
        {
            var ready = await this.SeedAsync(cancellationToken);
            if (ready.IsFailure)
            {
                return Result<SecretRecord>.Failure(ready);
            }

            StoredSecret item;
            lock (this.sync)
            {
                if (!this.items.TryGetValue(name, out item))
                {
                    return SecretFailure.Of<SecretRecord>("SecretMissing");
                }
            }

            if (SecretProvider.CheckState(item.Info, this.clock.GetUtcNow()) is { } failure)
            {
                return SecretFailure.Of<SecretRecord>(failure);
            }

            var result = await this.Encryption.UnprotectAsync(item, cancellationToken);
            this.telemetry.RecordOperation("unprotect", result);
            return result;
        }

        /// <inheritdoc />
        /// <example><code>var info = await store.GetInfoAsync("shipping", token);</code></example>
        public override async Task<Result<SecretInfo>> GetInfoAsync(string name, CancellationToken cancellationToken)
        {
            var ready = await this.SeedAsync(cancellationToken);
            if (ready.IsFailure)
            {
                return Result<SecretInfo>.Failure(ready);
            }

            lock (this.sync)
            {
                return this.items.TryGetValue(name, out var item)
                    ? Result<SecretInfo>.Success(item.Info) : SecretFailure.Of<SecretInfo>("SecretMissing");
            }
        }

        /// <inheritdoc />
        /// <example><code>var page = await store.ListAsync(new(), token);</code></example>
        public override async Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken)
        {
            var ready = await this.SeedAsync(cancellationToken);
            return ready.IsFailure ? Result<SecretPage>.Failure(ready) : await base.ListAsync(query, cancellationToken);
        }

        /// <inheritdoc />
        /// <example><code>var saved = await store.SetAsync(value, revision, token);</code></example>
        public async Task<Result<SecretInfo>> SetAsync(SecretRecord value, string expectedRevision, CancellationToken cancellationToken)
        {
            var ready = await this.SeedAsync(cancellationToken);
            if (ready.IsFailure)
            {
                return Result<SecretInfo>.Failure(ready);
            }

            var next = await this.ProtectAsync(value, cancellationToken);
            if (next.IsFailure)
            {
                return Result<SecretInfo>.Failure(next);
            }

            // Protect outside the lock. Check the revision at commit, after any asynchronous key lookup.
            lock (this.sync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                this.items.TryGetValue(value.Info.Name, out var current);
                if (expectedRevision != null && expectedRevision != (current?.Info.Revision ?? ""))
                {
                    return SecretFailure.Of<SecretInfo>("SecretConflict");
                }

                var item = next.Value;
                if (current != null && current.Info.Name != item.Info.Name)
                {
                    item = WithInfo(item, item.Info with { Name = current.Info.Name });
                }

                this.items[item.Info.Name] = item;
                return Result<SecretInfo>.Success(item.Info);
            }
        }

        /// <inheritdoc />
        /// <example><code>var result = await store.ChangeAsync(name, SecretOperation.Disable, null, revision, token);</code></example>
        public async Task<Result<SecretInfo>> ChangeAsync(string name, SecretOperation operation, string version, string expectedRevision, CancellationToken cancellationToken)
        {
            var ready = await this.SeedAsync(cancellationToken);
            if (ready.IsFailure)
            {
                return Result<SecretInfo>.Failure(ready);
            }

            lock (this.sync)
            {
                if (!this.items.TryGetValue(name, out var current))
                {
                    return SecretFailure.Of<SecretInfo>("SecretMissing");
                }

                if (expectedRevision != null && expectedRevision != current.Info.Revision)
                {
                    return SecretFailure.Of<SecretInfo>("SecretConflict");
                }

                if (operation == SecretOperation.Delete)
                {
                    this.items.Remove(name);
                    return Result<SecretInfo>.Success(current.Info);
                }

                var info = current.Info with { Enabled = operation == SecretOperation.Enable, Revision = Guid.NewGuid().ToString("N") };
                this.items[name] = WithInfo(current, info);
                return Result<SecretInfo>.Success(info);
            }
        }

        protected override IEnumerable<SecretInfo> Keys()
        {
            lock (this.sync)
            {
                return this.items.Values.Select(item => item.Info).ToArray();
            }
        }

        private static StoredSecret WithInfo(StoredSecret item, SecretInfo info) =>
            new(info, item.GetPayload(), item.Encrypted, item.KeyId);

        private async Task<Result<StoredSecret>> ProtectAsync(SecretRecord value, CancellationToken token)
        {
            var info = value.Info with
            {
                Version = value.Info.Version ?? Guid.NewGuid().ToString("N"),
                Revision = Guid.NewGuid().ToString("N")
            };
            var result = await this.Encryption.ProtectAsync(new SecretRecord(info, value.Reveal()), token);
            this.telemetry.RecordOperation("protect", result);
            return result;
        }

        private async ValueTask<Result> SeedAsync(CancellationToken token)
        {
            var seeds = Volatile.Read(ref this.pending);
            if (seeds == null)
            {
                return Result.Success();
            }

            // Certificate acquisition can be asynchronous. Publish only a complete batch and allow retries on failure.
            var batch = new Dictionary<string, StoredSecret>(StringComparer.OrdinalIgnoreCase);
            foreach (var seed in seeds)
            {
                var item = await this.ProtectAsync(seed, token);
                if (item.IsFailure)
                {
                    return item.Unwrap();
                }

                batch.Add(seed.Info.Name, item.Value);
            }

            lock (this.sync)
            {
                if (this.pending != null)
                {
                    this.items = batch;
                    Volatile.Write(ref this.pending, null);
                }
            }

            return Result.Success();
        }
    }
}
