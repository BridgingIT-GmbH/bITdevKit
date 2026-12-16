// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

/// <summary>Accumulates named module contributions before the host creates its immutable client policies.</summary>
/// <example><code>services.AddHttpClient("shipping").Configure(configuration);</code></example>
public sealed class HttpClientRegistration
{
    internal readonly string name;
    internal readonly HttpClientConfigurationBuilder code = new();
    internal IConfiguration section;
    private readonly List<ServiceDescriptor> requirements = [];

    internal HttpClientRegistration(string name) => this.name = name;

    internal void Configure(IServiceCollection services, IConfiguration configuration, Action<HttpClientConfigurationBuilder> configure)
    {
        if (configuration != null)
        {
            var next = configuration.GetSection($"HttpClients:{this.name}");
            if (this.section != null && !this.section.AsEnumerable().OrderBy(x => x.Key).SequenceEqual(next.AsEnumerable().OrderBy(x => x.Key)))
            {
                this.code.conflict = true;
            }

            this.section = next;
        }

        configure?.Invoke(this.code);
        foreach (var descriptor in this.requirements)
        {
            services.Remove(descriptor);
        }

        this.requirements.Clear();
        var auth = HttpAuthenticationOptions.Resolve(this.section, this.code.auth);
        foreach (var key in new[] { auth.key?.Value.Secret, auth.authorization?.Password?.Secret }.OfType<string>().Distinct())
        {
            var descriptor = ServiceDescriptor.Singleton(new SecretConsumer(key, "HttpClients", this.name));
            this.requirements.Add(descriptor);
            services.Add(descriptor);
        }

        var identity = auth.certificate;
        if (!string.IsNullOrWhiteSpace(identity))
        {
            Add(identity, CertificatePurpose.ClientAuthentication);
        }

        if (!(this.code.ignoreValidation ?? bool.TryParse(this.section?["IgnoreServerCertificateValidation"], out var ignore) && ignore))
        {
            foreach (var root in this.Roots())
            {
                Add(root, CertificatePurpose.CertificateAuthority);
            }
        }

        void Add(string certificateName, CertificatePurpose purpose)
        {
            var descriptor = ServiceDescriptor.Singleton(new CertificateRequirement(certificateName, $"HttpClients:{this.name}", purpose));
            this.requirements.Add(descriptor);
            services.Add(descriptor);
        }
    }

    internal string[] Roots() => (this.code.roots.Count > 0 ? this.code.roots :
        this.section?.GetSection("TrustedCertificateAuthorities").GetChildren().Select(x => x.Value) ?? [])
        .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    /// <summary>Materializes all client policies at host startup without touching credentials.</summary>
    /// <example><code>await host.StartAsync();</code></example>
    public sealed class Validation(HttpClientStatusProvider clients) : IHostedService
    {
        /// <inheritdoc />
        /// <example><code>await validation.StartAsync(cancellationToken);</code></example>
        public Task StartAsync(CancellationToken cancellationToken)
        {
            _ = clients;
            return Task.CompletedTask;
        }

        /// <inheritdoc />
        /// <example><code>await validation.StopAsync(cancellationToken);</code></example>
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
