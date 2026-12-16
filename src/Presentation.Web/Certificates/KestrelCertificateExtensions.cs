// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Microsoft.AspNetCore.Hosting;

using System.Net;
using System.Net.Security;
using BridgingIT.DevKit.Common;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

/// <summary>Registers a required HTTPS listener backed by a rotating certificate.</summary>
/// <example><code>builder.WebHost.UseNamedServerCertificate("public-https", 443);</code></example>
public static class KestrelCertificateExtensions
{
    /// <summary>Validates the certificate before binding, then leases the current generation for each TLS connection.</summary>
    /// <param name="builder">The web host that owns the listener.</param>
    /// <param name="name">The registered server certificate.</param>
    /// <param name="port">The HTTPS port. Use zero for an ephemeral port.</param>
    /// <param name="address">The local address to bind. Omit to listen on all interfaces.</param>
    /// <example><code>builder.WebHost.UseNamedServerCertificate("listener", 8443, IPAddress.Loopback);</code></example>
    public static IWebHostBuilder UseNamedServerCertificate(
        this IWebHostBuilder builder, string name, int port = 443, IPAddress address = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        builder.ConfigureServices(services =>
        {
            services.AddSingleton(new CertificateRequirement(name, "Kestrel", CertificatePurpose.ServerAuthentication));
            services.AddSingleton<IHostedService>(sp => new BindingCheck(sp, name));
        });

        return builder.ConfigureKestrel(options =>
        {
            if (address is null)
            {
                options.ListenAnyIP(port, Configure);
            }
            else
            {
                options.Listen(address, port, Configure);
            }
        });

        void Configure(ListenOptions listener)
        {
            listener.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = async context =>
                {
                    var lease = await AcquireAsync(listener.ApplicationServices, name, context.CancellationToken);
                    var tls = new SslServerAuthenticationOptions { ServerCertificate = lease.Certificate, AllowTlsResume = false };
                    context.Connection.ConnectionClosed.Register(static state => ((CertificateLease)state).Dispose(), lease);
                    return tls;
                }
            });
        }
    }

    private static async Task<CertificateLease> AcquireAsync(IServiceProvider services, string name, CancellationToken cancellationToken)
    {
        if (services.GetService<ICertificateProvider>() is { } provider)
        {
            var result = await provider.GetAsync(name, cancellationToken).ConfigureAwait(false);
            if (result.IsSuccess)
            {
                if (result.Value.HasPrivateKey)
                {
                    return result.Value;
                }

                result.Value.Dispose();
            }
        }

        throw new InvalidOperationException("The required HTTPS server certificate is unavailable.");
    }

    private sealed class BindingCheck(IServiceProvider services, string name) : IHostedLifecycleService
    {
        public async Task StartingAsync(CancellationToken cancellationToken)
        {
            try
            {
                using var lease = await AcquireAsync(services, name, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                services.GetRequiredService<ILogger<BindingCheck>>()
                    .LogError("Kestrel cannot bind HTTPS because certificate {CertificateName} is unavailable.", name);
                throw new InvalidOperationException("The required HTTPS server certificate is unavailable.");
            }
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
