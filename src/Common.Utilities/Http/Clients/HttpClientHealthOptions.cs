// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Text.Json.Serialization;

/// <summary>Describes a server-configured, bodyless diagnostic call and its readiness policy.</summary>
/// <example><code>var options = transport.GetOptions("shipping").Value;</code></example>
public sealed record HttpClientHealthOptions(
    string Endpoint = null,
    bool Enabled = true,
    bool AllowAnonymous = false,
    string Method = "GET",
    TimeSpan Timeout = default,
    int[] ExpectedStatusCodes = null,
    TimeSpan? Interval = null,
    TimeSpan? Freshness = null,
    TimeSpan? LatencyWarning = null,
    string Readiness = "DiagnosticsOnly",
    [property: JsonIgnore] Func<HttpResponseMessage, CancellationToken, Task<Result>> Validator = null)
{
    /// <summary>Gets the complete check deadline, five seconds by default.</summary>
    /// <example><code>var timeout = check.Timeout;</code></example>
    public TimeSpan Timeout { get; init; } = Timeout == default ? TimeSpan.FromSeconds(5) : Timeout;

    /// <summary>Gets the selected success codes. An empty set accepts any 2xx response.</summary>
    /// <example><code>var acceptsAnySuccess = check.ExpectedStatusCodes.Length == 0;</code></example>
    public int[] ExpectedStatusCodes { get; init; } = ExpectedStatusCodes ?? [];

    internal static readonly HttpClientHealthOptions Default = new();
}

/// <summary>Runs only the registered endpoint with the named client's trust and credential policy.</summary>
/// <example><code>var result = await transport.SendAsync("shipping", cancellationToken);</code></example>
public interface IHttpClientHealthTransport
{
    /// <summary>Gets each configured client name once.</summary>
    /// <example><code>foreach (var name in transport.Names) Inspect(name);</code></example>
    IReadOnlyList<string> Names { get; }

    /// <summary>Reads check settings without sending a request.</summary>
    /// <example><code>var options = transport.GetOptions("shipping");</code></example>
    Result<HttpClientHealthOptions> GetOptions(string name);

    /// <summary>Sends the configured request. The caller owns a successful response and the validation deadline.</summary>
    /// <example><code>var response = await transport.SendAsync("shipping", cancellationToken);</code></example>
    Task<Result<HttpResponseMessage>> SendAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>Overrides individual check options after configuration binding.</summary>
/// <example><code>client.WithHealthCheck(h =&gt; h.WithEndpoint("/health"));</code></example>
public sealed class HttpClientHealthBuilder
{
    internal HttpClientHealthOptions options;

    internal HttpClientHealthBuilder(HttpClientHealthOptions options) => this.options = options;

    /// <summary>Sets the only endpoint available to diagnostics.</summary>
    /// <example><code>health.WithEndpoint("/health");</code></example>
    public HttpClientHealthBuilder WithEndpoint(string endpoint)
    {
        this.options = this.options with { Endpoint = endpoint };
        return this;
    }

    /// <summary>Enables or disables checks while retaining the endpoint.</summary>
    /// <example><code>health.Enabled(false);</code></example>
    public HttpClientHealthBuilder Enabled(bool enabled = true)
    {
        this.options = this.options with { Enabled = enabled };
        return this;
    }

    /// <summary>Omits credentials for this check unless the client requires authentication.</summary>
    /// <example><code>health.AllowAnonymous();</code></example>
    public HttpClientHealthBuilder AllowAnonymous(bool enabled = true)
    {
        this.options = this.options with { AllowAnonymous = enabled };
        return this;
    }

    /// <summary>Selects the HTTP method for bodyless checks.</summary>
    /// <example><code>health.WithMethod("HEAD");</code></example>
    public HttpClientHealthBuilder WithMethod(string method)
    {
        this.options = this.options with { Method = method };
        return this;
    }

    /// <summary>Sets the total check deadline.</summary>
    /// <example><code>health.WithTimeout(TimeSpan.FromSeconds(3));</code></example>
    public HttpClientHealthBuilder WithTimeout(TimeSpan timeout)
    {
        this.options = this.options with { Timeout = timeout };
        return this;
    }

    /// <summary>Replaces the default 2xx success range.</summary>
    /// <example><code>health.WithExpectedStatusCodes(200, 202);</code></example>
    public HttpClientHealthBuilder WithExpectedStatusCodes(params int[] codes)
    {
        this.options = this.options with { ExpectedStatusCodes = codes.ToArray() };
        return this;
    }

    /// <summary>Schedules periodic checks or selects manual checks only.</summary>
    /// <example><code>health.WithInterval(TimeSpan.FromMinutes(1));</code></example>
    public HttpClientHealthBuilder WithInterval(TimeSpan? interval)
    {
        this.options = this.options with { Interval = interval };
        return this;
    }

    /// <summary>Limits the age of a fresh observation.</summary>
    /// <example><code>health.WithFreshness(TimeSpan.FromMinutes(2));</code></example>
    public HttpClientHealthBuilder WithFreshness(TimeSpan? freshness)
    {
        this.options = this.options with { Freshness = freshness };
        return this;
    }

    /// <summary>Marks slower successful checks as degraded.</summary>
    /// <example><code>health.WithLatencyWarning(TimeSpan.FromSeconds(1));</code></example>
    public HttpClientHealthBuilder WithLatencyWarning(TimeSpan? threshold)
    {
        this.options = this.options with { LatencyWarning = threshold };
        return this;
    }

    /// <summary>Selects DiagnosticsOnly, Optional or Required.</summary>
    /// <example><code>health.WithReadiness("Optional");</code></example>
    public HttpClientHealthBuilder WithReadiness(string policy)
    {
        this.options = this.options with { Readiness = policy };
        return this;
    }

    /// <summary>Validates a response after the status check succeeds.</summary>
    /// <example><code>health.WithValidator(ValidateAsync);</code></example>
    public HttpClientHealthBuilder WithValidator(Func<HttpResponseMessage, CancellationToken, Task<Result>> validator)
    {
        this.options = this.options with { Validator = validator };
        return this;
    }
}
