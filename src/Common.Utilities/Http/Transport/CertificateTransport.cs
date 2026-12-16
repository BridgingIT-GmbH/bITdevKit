// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Net;
using System.Net.Security;
using System.Security.Cryptography.X509Certificates;

/// <summary>Keeps TLS connection pools isolated by request purpose, client identity and root generations.</summary>
/// <example><code>using var handler = CertificateTransport.CreateHandler([root], identity);</code></example>
public sealed class CertificateTransport : IDisposable
{
    private readonly Lock gate = new();
    private readonly Dictionary<RequestPurpose, Pool> pools = [];
    private bool disposed;

    /// <summary>Creates a redirect-free transport. The caller retains the supplied certificates for its lifetime.</summary>
    /// <example><code>using var handler = CertificateTransport.CreateHandler([root]);</code></example>
    public static SocketsHttpHandler CreateHandler(IEnumerable<X509Certificate2> roots, X509Certificate2 clientCertificate = null,
        bool ignoreServerCertificateValidation = false)
    {
        var ssl = new SslClientAuthenticationOptions();
        if (clientCertificate != null)
        {
            ssl.ClientCertificates = new X509CertificateCollection { clientCertificate };
        }

        if (ignoreServerCertificateValidation)
        {
            ssl.RemoteCertificateValidationCallback = static (_, _, _, _) => true;
        }
        else if (roots?.ToArray() is { Length: > 0 } selected)
        {
            var policy = new X509ChainPolicy
            {
                TrustMode = X509ChainTrustMode.CustomRootTrust,
                RevocationMode = X509RevocationMode.NoCheck,
                ApplicationPolicy = { new("1.3.6.1.5.5.7.3.1") }
            };
            policy.CustomTrustStore.AddRange(selected);
            ssl.CertificateChainPolicy = policy;
        }

        return new SocketsHttpHandler
        {
            SslOptions = ssl,
            AllowAutoRedirect = false,
            UseCookies = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2)
        };
    }

    internal async Task<HttpResponseMessage> SendAsync(HttpOperation operation, HttpRequestMessage request, CancellationToken token)
    {
        var pool = this.Rent(operation);
        try
        {
            var response = await pool.transport.SendAsync(request, token).ConfigureAwait(false);
            response.Content = new LeasedContent(response.Content, pool);
            return response;
        }
        catch
        {
            pool.Release();
            throw;
        }
    }

    /// <summary>Releases idle pools immediately while active responses retain their own references.</summary>
    /// <example><code>transport.Dispose();</code></example>
    public void Dispose()
    {
        lock (this.gate)
        {
            this.disposed = true;
            foreach (var pool in this.pools.Values) { pool.Release(); }

            this.pools.Clear();
        }
    }

    private Pool Rent(HttpOperation operation)
    {
        var credentials = operation.credentials;
        var generations = credentials.leases.Select(l => l.Generation).ToArray();
        lock (this.gate)
        {
            ObjectDisposedException.ThrowIf(this.disposed, this);
            if (!this.pools.TryGetValue(operation.purpose, out var current) || !current.generations.SequenceEqual(generations))
            {
                var handler = CreateHandler(credentials.leases.Where(l => l != credentials.identity).Select(l => l.Certificate),
                    credentials.identity?.Certificate, operation.client.bypass);
                var next = new Pool(handler, generations, credentials.leases.ToArray());
                credentials.leases.Clear();
                this.pools[operation.purpose] = next;
                current?.Release();
                current = next;
            }

            current.Retain();
            return current;
        }
    }

    private sealed class Pool(SocketsHttpHandler handler, long[] versions, CertificateLease[] leases)
    {
        internal readonly HttpMessageInvoker transport = new(handler);
        internal readonly long[] generations = versions;
        private int references = 1;

        internal void Retain() => Interlocked.Increment(ref this.references);

        internal void Release()
        {
            if (Interlocked.Decrement(ref this.references) != 0) { return; }

            this.transport.Dispose();
            foreach (var lease in leases) { lease.Dispose(); }
        }
    }

    private sealed class LeasedContent : HttpContent
    {
        private readonly HttpContent inner;
        private Pool pool;

        internal LeasedContent(HttpContent inner, Pool pool)
        {
            this.inner = inner;
            this.pool = pool;
            foreach (var header in inner.Headers.NonValidated)
            {
                this.Headers.TryAddWithoutValidation(header.Key, header.Value);
            }
        }

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context) => this.inner.CopyToAsync(stream, context);

        protected override Task SerializeToStreamAsync(Stream stream, TransportContext context, CancellationToken token) =>
            this.inner.CopyToAsync(stream, context, token);

        protected override Task<Stream> CreateContentReadStreamAsync() => this.inner.ReadAsStreamAsync();

        protected override Task<Stream> CreateContentReadStreamAsync(CancellationToken token) => this.inner.ReadAsStreamAsync(token);

        protected override Stream CreateContentReadStream(CancellationToken token) => this.inner.ReadAsStream(token);

        protected override bool TryComputeLength(out long length)
        {
            length = this.inner.Headers.ContentLength ?? 0;
            return this.inner.Headers.ContentLength.HasValue;
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && Interlocked.Exchange(ref this.pool, null) is { } owner)
            {
                try { this.inner.Dispose(); }
                finally { owner.Release(); }
            }

            base.Dispose(disposing);
        }
    }
}
