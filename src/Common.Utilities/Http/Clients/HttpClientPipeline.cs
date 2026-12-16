// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Options;

/// <summary>Completes factory handler composition after all named and global registrations have run.</summary>
/// <example><code>services.AddHttpClient("shipping").Configure(c =&gt; c.WithResilience());</code></example>
public sealed class HttpClientPipeline : IHttpMessageHandlerBuilderFilter
{
    private static readonly HttpRequestOptionsKey<ClientSettings> Settings = new("bdk.http-client-settings");

    internal static void RegisterFactory(IServiceCollection services)
    {
        // Keep the original factory for unrelated clients, including custom registrations and their DI lifetimes.
        var original = services.Last(d => !d.IsKeyedService && d.ServiceType == typeof(IHttpClientFactory));
        var key = new object();
        services[services.IndexOf(original)] = original.ImplementationInstance is IHttpClientFactory instance
            ? ServiceDescriptor.KeyedSingleton(key, instance)
            : original.ImplementationType is { } type
                ? ServiceDescriptor.DescribeKeyed(original.ServiceType, key, type, original.Lifetime)
                : ServiceDescriptor.DescribeKeyed(original.ServiceType, key, (sp, _) => original.ImplementationFactory(sp), original.Lifetime);
        services.Add(ServiceDescriptor.Describe(original.ServiceType, sp => new ClientFactory(
            sp.GetRequiredKeyedService<IHttpClientFactory>(key), sp.GetRequiredService<IHttpMessageHandlerFactory>(),
            sp.GetRequiredService<IOptionsMonitor<HttpClientFactoryOptions>>(), sp), original.Lifetime));
    }

    internal static (Uri Address, TimeSpan Timeout) GetSettings(HttpClientProfile profile, HttpRequestMessage request)
    {
        request.Options.TryGetValue(Settings, out var settings);
        return (profile.address ?? settings?.Address, profile.hasTimeout ? profile.timeout : settings?.Timeout ?? profile.timeout);
    }

    private sealed record ClientSettings(Uri Address, TimeSpan Timeout);

    private sealed class ClientFactory(IHttpClientFactory original, IHttpMessageHandlerFactory handlers,
        IOptionsMonitor<HttpClientFactoryOptions> options, IServiceProvider services) : IHttpClientFactory
    {
        private readonly HashSet<string> names = services.GetServices<HttpClientRegistration>().Select(r => r.name).ToHashSet(StringComparer.Ordinal);

        /// <inheritdoc />
        /// <example><code>using var client = factory.CreateClient("shipping");</code></example>
        public HttpClient CreateClient(string name)
        {
            if (!this.names.Contains(name))
            {
                return original.CreateClient(name);
            }

            // Handler chains are pooled by name. Only this outer handler belongs to one configured client.
            var binding = new ClientBinding(handlers.CreateHandler(name));
            var client = new HttpClient(binding, disposeHandler: false);
            foreach (var configure in options.Get(name).HttpClientActions)
            {
                configure(client);
            }

            binding.settings = new(client.BaseAddress, client.Timeout);
            services.GetRequiredService<HttpClientStatusProvider>().Find(name).recorder.ObserveClient(client.BaseAddress, client.Timeout);
            return client;
        }
    }

    private sealed class ClientBinding(HttpMessageHandler inner) : DelegatingHandler(inner)
    {
        internal ClientSettings settings;

        protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw OutboundRequestHandler.SynchronousSendNotSupported();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            request.Options.Set(Settings, this.settings);
            return base.SendAsync(request, cancellationToken);
        }
    }

    /// <summary>Preserves host handlers and applies policy only to participating names.</summary>
    /// <example><code>var build = filter.Configure(next);</code></example>
    public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
    {
        next(builder);
        if (builder.Services.GetServices<HttpClientRegistration>().Any(r => r.name == builder.Name))
        {
            Build(builder, builder.Services.GetRequiredService<HttpClientStatusProvider>().Find(builder.Name));
        }
    };

    private static void Build(HttpMessageHandlerBuilder builder, HttpClientProfile profile)
    {
        var native = false;
        switch (builder.PrimaryHandler)
        {
            case SocketsHttpHandler sockets:
                sockets.AllowAutoRedirect = false;
                sockets.UseCookies = false;
                native = true;
                break;
            case HttpClientHandler http:
                http.AllowAutoRedirect = false;
                http.UseCookies = false;
                native = true;
                break;
        }

        var resilience = builder.AdditionalHandlers.OfType<ResilienceHandler>().ToArray();
        foreach (var handler in resilience) { builder.AdditionalHandlers.Remove(handler); }

        profile.hostResilience = resilience.Length > 0;
        var managesTls = native && (profile.bypass || profile.roots.Length > 0 || profile.auth.certificate != null);
        builder.AdditionalHandlers.Add(new OutboundRequestHandler(profile, builder.Services.GetRequiredService<IServiceScopeFactory>(),
            resilience, managesTls));
    }
}
