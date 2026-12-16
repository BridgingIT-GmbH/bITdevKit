// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.Azure;

using System.Security.Cryptography;
using BridgingIT.DevKit.Common;
using global::Azure;
using global::Azure.Identity;
using global::Azure.Security.KeyVault.Secrets;

/// <summary>Backs Secrets with one Azure Key Vault. Only trust classification tags when vault tag writers may authorize disclosure.</summary>
/// <example><code>services.AddSecrets(s =&gt; s.WithAzureKeyVault(client));</code></example>
public sealed class AzureKeyVaultSecretsProvider(
    SecretClient client, bool trustClassificationTags = false, HttpClient healthClient = null, TimeProvider timeProvider = null) : ISecretStore
{
    private const int MaxEncodedBytes = 25 * 1024;
    private const string Classification = "bdk-is-secret";
    private const string Description = "bdk-description";
    private const string EncodingTag = "file-encoding";
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly HttpClient Probe = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    });
    private readonly HmacContinuationTokenProtector cursors = new(RandomNumberGenerator.GetBytes(32));

    /// <summary>Supports native management, history and recovery. The host still controls write access.</summary>
    /// <example><code>var canRecover = store.Capabilities.Recovery;</code></example>
    public SecretCapabilities Capabilities { get; } = new(List: true, Write: true, Versions: true, Recovery: true);

    /// <summary>Reads the current value by name without enumerating the vault or falling back to history.</summary>
    /// <example><code>var record = await store.ReadAsync("shipping", token);</code></example>
    public Task<Result<SecretRecord>> ReadAsync(string name, CancellationToken cancellationToken = default) =>
        RunAsync(name, async () =>
        {
            var secret = (await client.GetSecretAsync(name, null, cancellationToken).ConfigureAwait(false)).Value;
            var info = this.Metadata(secret.Properties);
            var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
            if (!info.Enabled || secret.Properties.NotBefore > now)
            {
                return SecretFailure.Of<SecretRecord>("SecretDisabled");
            }

            return info.ExpiresAt <= now ? SecretFailure.Of<SecretRecord>("SecretExpired") : Decode(secret, info);
        }, cancellationToken);

    /// <summary>Probes vault reachability without a credential, key lookup or permission to list.</summary>
    /// <example><code>var health = await store.CheckHealthAsync(token);</code></example>
    public async Task<Result> CheckHealthAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            if (!AzureCredentialOptions.IsValidVault(client.VaultUri))
            {
                return SecretFailure.Of("ConfigurationError");
            }

            using var response = await (healthClient ?? Probe).GetAsync(new Uri(client.VaultUri, "/healthstatus"),
                HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode ? Result.Success() : SecretFailure.Of("SecretUnavailable");
        }
        catch (Exception exception)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return SecretFailure.Of(FailureCode(exception));
        }
    }

    /// <summary>Inspects current version metadata, including a disabled version, without fetching a value.</summary>
    /// <example><code>var info = await store.GetInfoAsync("shipping", token);</code></example>
    public Task<Result<SecretInfo>> GetInfoAsync(string name, CancellationToken cancellationToken = default) =>
        RunAsync(name, async () =>
        {
            var properties = await this.CurrentAsync(name, cancellationToken).ConfigureAwait(false);
            return properties == null ? SecretFailure.Of<SecretInfo>("SecretMissing") : Result<SecretInfo>.Success(this.Metadata(properties));
        }, cancellationToken);

    /// <summary>Lists one native page of current or deleted metadata. A denied listing produces a partial view.</summary>
    /// <example><code>var page = await store.ListAsync(new SecretQuery(Deleted: true), token);</code></example>
    public Task<Result<SecretPage>> ListAsync(SecretQuery query, CancellationToken cancellationToken = default) =>
        query.Deleted
            ? this.PageAsync(query, "deleted", () => client.GetDeletedSecretsAsync(cancellationToken), (item, _) => this.Deleted(item), cancellationToken)
            : this.PageAsync(query, "current", () => client.GetPropertiesOfSecretsAsync(cancellationToken), (item, _) => this.Metadata(item), cancellationToken);

    /// <summary>Pages through metadata for a single key. Only the first version of the initial page is current.</summary>
    /// <example><code>var history = await store.ListVersionsAsync("shipping", new(), token);</code></example>
    public Task<Result<SecretPage>> ListVersionsAsync(string name, SecretQuery query, CancellationToken cancellationToken = default) =>
        this.PageAsync(query, "versions/" + name, () => client.GetPropertiesOfSecretVersionsAsync(name, cancellationToken),
            (item, first) => this.Metadata(item) with { IsCurrent = first }, cancellationToken, name ?? string.Empty);

    /// <summary>Creates a version after a revision precheck. Key Vault cannot enforce atomic insert-only writes.</summary>
    /// <example><code>var info = await store.SetAsync(record, revision, token);</code></example>
    public Task<Result<SecretInfo>> SetAsync(SecretRecord value, string expectedRevision, CancellationToken cancellationToken = default) =>
        RunAsync(value?.Info.Name, async () =>
        {
            if (expectedRevision == string.Empty)
            {
                // Checking for absence before an unconditional Set would race another writer.
                return SecretFailure.Of<SecretInfo>("SecretUnsupported");
            }

            if (expectedRevision != null && !await this.MatchesAsync(value.Info.Name, expectedRevision, cancellationToken).ConfigureAwait(false))
            {
                return SecretFailure.Of<SecretInfo>("SecretConflict");
            }

            return await this.WriteAsync(value, cancellationToken).ConfigureAwait(false);
        }, cancellationToken);

    /// <summary>Changes availability, copies a retained version, or awaits native soft deletion or recovery.</summary>
    /// <example><code>var outcome = await store.ChangeAsync("shipping", SecretOperation.Recover, null, null, token);</code></example>
    public Task<Result<SecretInfo>> ChangeAsync(string name, SecretOperation operation, string version, string expectedRevision,
        CancellationToken cancellationToken = default) =>
        RunAsync(name, async () =>
        {
            if (operation == SecretOperation.Recover)
            {
                if (expectedRevision != null &&
                    this.Deleted((await client.GetDeletedSecretAsync(name, cancellationToken).ConfigureAwait(false)).Value).Revision != expectedRevision)
                {
                    return SecretFailure.Of<SecretInfo>("SecretConflict");
                }

                var recovery = await client.StartRecoverDeletedSecretAsync(name, cancellationToken).ConfigureAwait(false);
                var recovered = await recovery.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);
                return Result<SecretInfo>.Success(this.Metadata(recovered.Value));
            }

            if (operation is SecretOperation.Enable or SecretOperation.Disable)
            {
                var current = await this.CurrentAsync(name, cancellationToken).ConfigureAwait(false);
                if (current == null)
                {
                    return SecretFailure.Of<SecretInfo>("SecretMissing");
                }

                if (expectedRevision != null && this.Metadata(current).Revision != expectedRevision)
                {
                    return SecretFailure.Of<SecretInfo>("SecretConflict");
                }

                current.Enabled = operation == SecretOperation.Enable;
                var updated = await client.UpdateSecretPropertiesAsync(current, cancellationToken).ConfigureAwait(false);
                return Result<SecretInfo>.Success(this.Metadata(updated.Value));
            }

            if (expectedRevision != null && !await this.MatchesAsync(name, expectedRevision, cancellationToken).ConfigureAwait(false))
            {
                return SecretFailure.Of<SecretInfo>("SecretConflict");
            }

            if (operation == SecretOperation.Delete)
            {
                var deletion = await client.StartDeleteSecretAsync(name, cancellationToken).ConfigureAwait(false);
                var deleted = await deletion.WaitForCompletionAsync(cancellationToken).ConfigureAwait(false);
                return Result<SecretInfo>.Success(this.Deleted(deleted.Value));
            }

            if (operation != SecretOperation.Restore)
            {
                return SecretFailure.Of<SecretInfo>("SecretUnsupported");
            }

            if (!AzureCredentialOptions.IsValidName(version))
            {
                return SecretFailure.Of<SecretInfo>("SecretInvalidName");
            }

            var past = (await client.GetSecretAsync(name, version, cancellationToken).ConfigureAwait(false)).Value;
            var original = Decode(past, this.Metadata(past.Properties));
            return original.IsFailure ? SecretFailure.Of<SecretInfo>(SecretFailure.Code(original))
                : await this.WriteAsync(original.Value, cancellationToken, past.Properties).ConfigureAwait(false);
        }, cancellationToken);

    private async Task<Result<SecretInfo>> WriteAsync(SecretRecord record, CancellationToken token, SecretProperties original = null)
    {
        var info = record.Info;
        if (!info.IsBinary && IsBinaryContent(info.ContentType))
        {
            return SecretFailure.Of<SecretInfo>("SecretTypeMismatch");
        }

        var bytes = record.Reveal();
        try
        {
            if (bytes.Length > (info.IsBinary ? MaxEncodedBytes / 4 * 3 : MaxEncodedBytes))
            {
                return SecretFailure.Of<SecretInfo>("SecretTooLarge");
            }

            var secret = new KeyVaultSecret(info.Name, info.IsBinary ? Convert.ToBase64String(bytes) : Utf8.GetString(bytes));
            var properties = secret.Properties;
            properties.Enabled = info.Enabled;
            properties.ExpiresOn = info.ExpiresAt?.ToUniversalTime();
            properties.ContentType = info.ContentType ?? (info.IsBinary ? "application/octet-stream" : null);
            if (original != null)
            {
                properties.NotBefore = original.NotBefore;
                foreach (var tag in original.Tags)
                {
                    properties.Tags[tag.Key] = tag.Value;
                }
            }

            properties.Tags[Classification] = info.IsSecret ? "true" : "false";
            if (info.Description != null)
            {
                properties.Tags[Description] = info.Description;
            }

            if (info.IsBinary)
            {
                properties.Tags[EncodingTag] = "base64";
            }

            var saved = await client.SetSecretAsync(secret, token).ConfigureAwait(false);
            return Result<SecretInfo>.Success(this.Metadata(saved.Value.Properties));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private static Result<SecretRecord> Decode(KeyVaultSecret secret, SecretInfo info)
    {
        if (secret.Value == null)
        {
            return SecretFailure.Of<SecretRecord>("SecretInvalidValue");
        }

        var bytes = info.IsBinary ? Convert.FromBase64String(secret.Value) : Utf8.GetBytes(secret.Value);
        try
        {
            return Result<SecretRecord>.Success(new SecretRecord(info, bytes));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private SecretInfo Metadata(SecretProperties properties)
    {
        var tags = properties.Tags;
        var binary = IsBinaryContent(properties.ContentType) ||
            (tags.TryGetValue(EncodingTag, out var encoding) && string.Equals(encoding, "base64", StringComparison.OrdinalIgnoreCase));
        var sensitive = !trustClassificationTags || !tags.TryGetValue(Classification, out var tag) ||
            !string.Equals(tag, "false", StringComparison.OrdinalIgnoreCase);
        return new SecretInfo(properties.Name, properties.Version,
            properties.Version == null ? null : $"{properties.Version}/{properties.UpdatedOn?.UtcTicks}/{properties.Enabled}",
            sensitive, binary, properties.ContentType, tags.TryGetValue(Description, out var description) ? description : null,
            properties.Enabled != false, properties.ExpiresOn?.ToUniversalTime(), properties.CreatedOn?.ToUniversalTime(), properties.UpdatedOn?.ToUniversalTime());
    }

    private SecretInfo Deleted(DeletedSecret item) => this.Metadata(item.Properties) with
    {
        // The list omits the version ID that the individual lookup returns. Both describe the same deletion.
        Revision = item.DeletedOn is { } deleted
            ? FormattableString.Invariant($"deleted/{SecretNames.Normalize(item.Properties.Name)}/{deleted.UtcTicks}/{item.ScheduledPurgeDate?.UtcTicks}")
            : null,
        DeletedAt = item.DeletedOn?.ToUniversalTime(),
        RecoverUntil = item.ScheduledPurgeDate?.ToUniversalTime()
    };

    private static bool IsBinaryContent(string type) => string.Equals(type, "application/x-pkcs12", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(type, "application/octet-stream", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> MatchesAsync(string name, string expectedRevision, CancellationToken token)
    {
        var current = await this.CurrentAsync(name, token).ConfigureAwait(false);
        return current != null && this.Metadata(current).Revision == expectedRevision;
    }

    private async Task<SecretProperties> CurrentAsync(string name, CancellationToken token)
    {
        await foreach (var item in client.GetPropertiesOfSecretVersionsAsync(name, token).WithCancellation(token).ConfigureAwait(false))
        {
            return item;
        }

        return null;
    }

    private async Task<Result<SecretPage>> PageAsync<T>(SecretQuery query, string kind, Func<AsyncPageable<T>> pages,
        Func<T, bool, SecretInfo> map, CancellationToken token, string name = null) where T : notnull
    {
        token.ThrowIfCancellationRequested();
        if (name != null && !AzureCredentialOptions.IsValidName(name))
        {
            return SecretFailure.Of<SecretPage>("SecretInvalidName");
        }

        try
        {
            // A native continuation may be a URL. Authenticate it before passing it back to the SDK.
            var purpose = $"AzureKeyVault/{kind}/{query.Prefix}";
            var cursor = query.ContinuationToken == null ? new Cursor(null, 0)
                : OpaqueContinuationTokenCodec.Deserialize<Cursor>(query.ContinuationToken, purpose, this.cursors);
            var size = Math.Clamp(query.PageSize, 1, 25);
            await foreach (var page in pages().AsPages(cursor.Native, size).WithCancellation(token).ConfigureAwait(false))
            {
                var items = new List<SecretInfo>(size);
                var index = cursor.Offset;
                while (index < page.Values.Count && items.Count < size)
                {
                    var item = map(page.Values[index], index == 0 && cursor.Native == null);
                    if (item.Name.StartsWith(query.Prefix ?? "", StringComparison.OrdinalIgnoreCase))
                    {
                        items.Add(item);
                    }

                    index++;
                }

                var next = index < page.Values.Count ? new Cursor(cursor.Native, index)
                    : page.ContinuationToken == null ? null : new Cursor(page.ContinuationToken, 0);
                return Result<SecretPage>.Success(new(items.AsReadOnly(), next == null ? null
                    : OpaqueContinuationTokenCodec.Serialize(next, purpose, this.cursors)));
            }

            return Result<SecretPage>.Success(new([]));
        }
        catch (RequestFailedException exception) when (exception.Status == 403)
        {
            token.ThrowIfCancellationRequested();
            return Result<SecretPage>.Success(new([], IsPartial: true));
        }
        catch (Exception exception)
        {
            token.ThrowIfCancellationRequested();
            return SecretFailure.Of<SecretPage>(exception is FormatException ? "SecretInvalidCursor" : FailureCode(exception));
        }
    }

    private static async Task<Result<T>> RunAsync<T>(string name, Func<Task<Result<T>>> operation, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!AzureCredentialOptions.IsValidName(name))
        {
            return SecretFailure.Of<T>("SecretInvalidName");
        }

        try
        {
            return await operation().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            token.ThrowIfCancellationRequested();
            return SecretFailure.Of<T>(FailureCode(exception));
        }
    }

    private static string FailureCode(Exception exception) => exception switch
    {
        RequestFailedException { Status: 401 or 403 } or AuthenticationFailedException => "SecretDenied",
        RequestFailedException { Status: 404 } => "SecretMissing",
        RequestFailedException { Status: 409 or 412 } => "SecretConflict",
        RequestFailedException { Status: 413 } => "SecretTooLarge",
        RequestFailedException { Status: 429 } => "SecretThrottled",
        RequestFailedException { Status: 400 } => "SecretInvalidValue",
        OperationCanceledException or TimeoutException => "Timeout",
        FormatException or DecoderFallbackException or EncoderFallbackException => "SecretInvalidEncoding",
        _ => "SecretUnavailable"
    };

    private sealed record Cursor(string Native, int Offset);
}
