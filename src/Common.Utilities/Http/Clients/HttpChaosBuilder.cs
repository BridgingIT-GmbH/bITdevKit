// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Net;
using Microsoft.Extensions.Configuration;

/// <summary>Defines one rule's trigger and optional exact method and path filters.</summary>
/// <example><code>trigger.First(2).ForMethod(HttpMethod.Get).ForPath("/orders");</code></example>
public sealed class HttpChaosTrigger
{
    internal string kind;
    internal double value;
    internal string method;
    internal string path;
    internal bool invalid;

    internal HttpChaosTrigger() { }

    /// <summary>Fires only for the first matching attempts.</summary>
    /// <example><code>trigger.First(2);</code></example>
    public HttpChaosTrigger First(int count) => this.Set("First", count);

    /// <summary>Fires at multiples of the specified matching interval.</summary>
    /// <example><code>trigger.Every(5);</code></example>
    public HttpChaosTrigger Every(int interval) => this.Set("Every", interval);

    /// <summary>Fires on all matching attempts.</summary>
    /// <example><code>trigger.Always();</code></example>
    public HttpChaosTrigger Always() => this.Set("Always", 1);

    /// <summary>Draws a probability for each matching attempt.</summary>
    /// <example><code>trigger.Probability(0.1);</code></example>
    public HttpChaosTrigger Probability(double probability) => this.Set("Probability", probability);

    /// <summary>Restricts the trigger to an HTTP method.</summary>
    /// <example><code>trigger.ForMethod(HttpMethod.Post);</code></example>
    public HttpChaosTrigger ForMethod(HttpMethod method)
    {
        this.method = method.Method;
        return this;
    }

    /// <summary>Matches the absolute path without the query string.</summary>
    /// <example><code>trigger.ForPath("/orders");</code></example>
    public HttpChaosTrigger ForPath(string path)
    {
        this.path = path;
        return this;
    }

    internal HttpChaosTrigger Set(string kind, double value)
    {
        this.invalid |= this.kind != null || !double.IsFinite(value) || kind switch
        {
            "First" or "Every" => value is <= 0 or > int.MaxValue || value != Math.Truncate(value),
            "Always" => false,
            "Probability" => value is < 0 or > 1,
            _ => true
        };
        this.kind = kind;
        this.value = value;
        return this;
    }
}

/// <summary>Builds ordered, per-client simulations. Rules remain inactive until explicitly enabled.</summary>
/// <example><code>client.WithChaos(c =&gt; c.Enabled().InjectTimeout(0.1));</code></example>
public sealed class HttpChaosBuilder
{
    internal sealed record Rule(string Type, HttpChaosTrigger Trigger, HttpStatusCode Status = default,
        TimeSpan? Delay = null, TimeSpan? Maximum = null, string Challenge = null,
        IReadOnlyDictionary<string, string> Headers = null, string Body = null);

    internal readonly List<Rule> rules = [];
    internal bool enabled;
    internal int? seed;

    internal HttpChaosBuilder() { }

    /// <summary>Enables or suspends all simulations for this client.</summary>
    /// <example><code>chaos.Enabled(false);</code></example>
    public HttpChaosBuilder Enabled(bool enabled = true)
    {
        this.enabled = enabled;
        return this;
    }

    /// <summary>Seeds the random sequence shared by this client's rules.</summary>
    /// <example><code>chaos.WithSeed(123);</code></example>
    public HttpChaosBuilder WithSeed(int seed)
    {
        this.seed = seed;
        return this;
    }

    /// <summary>Simulates an HTTP status with a probability per attempt.</summary>
    /// <example><code>chaos.InjectStatusCode(0.1, HttpStatusCode.ServiceUnavailable);</code></example>
    public HttpChaosBuilder InjectStatusCode(double probability, HttpStatusCode status) =>
        this.InjectStatusCode(status, t => t.Probability(probability));

    /// <summary>Simulates an HTTP status on selected matching attempts.</summary>
    /// <example><code>chaos.InjectStatusCode(HttpStatusCode.ServiceUnavailable, t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectStatusCode(HttpStatusCode status, Action<HttpChaosTrigger> trigger) =>
        this.Add(new("StatusCode", Select(trigger), status));

    /// <summary>Simulates a 429 response with optional Retry-After with a probability per attempt.</summary>
    /// <example><code>chaos.InjectRateLimit(0.1, TimeSpan.FromSeconds(2));</code></example>
    public HttpChaosBuilder InjectRateLimit(double probability, TimeSpan? retryAfter) =>
        this.InjectRateLimit(retryAfter, t => t.Probability(probability));

    /// <summary>Simulates a 429 response with optional Retry-After on selected matching attempts.</summary>
    /// <example><code>chaos.InjectRateLimit(TimeSpan.FromSeconds(2), t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectRateLimit(TimeSpan? retryAfter, Action<HttpChaosTrigger> trigger) =>
        this.Add(new("RateLimit", Select(trigger), HttpStatusCode.TooManyRequests, retryAfter));

    /// <summary>Simulates a network exception with a probability per attempt.</summary>
    /// <example><code>chaos.InjectNetworkFailure(0.1);</code></example>
    public HttpChaosBuilder InjectNetworkFailure(double probability) =>
        this.InjectNetworkFailure(t => t.Probability(probability));

    /// <summary>Simulates a network exception on selected matching attempts.</summary>
    /// <example><code>chaos.InjectNetworkFailure(t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectNetworkFailure(Action<HttpChaosTrigger> trigger) =>
        this.Add(new("NetworkFailure", Select(trigger)));

    /// <summary>Simulates a timeout that honors cancellation with a probability per attempt.</summary>
    /// <example><code>chaos.InjectTimeout(0.1);</code></example>
    public HttpChaosBuilder InjectTimeout(double probability) =>
        this.InjectTimeout(t => t.Probability(probability));

    /// <summary>Simulates a timeout that honors cancellation on selected matching attempts.</summary>
    /// <example><code>chaos.InjectTimeout(t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectTimeout(Action<HttpChaosTrigger> trigger) =>
        this.Add(new("Timeout", Select(trigger)));

    /// <summary>Simulates fixed latency with a probability per attempt.</summary>
    /// <example><code>chaos.InjectLatency(0.1, TimeSpan.FromSeconds(1));</code></example>
    public HttpChaosBuilder InjectLatency(double probability, TimeSpan delay) =>
        this.InjectLatency(delay, t => t.Probability(probability));

    /// <summary>Simulates fixed latency on selected matching attempts.</summary>
    /// <example><code>chaos.InjectLatency(TimeSpan.FromSeconds(1), t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectLatency(TimeSpan delay, Action<HttpChaosTrigger> trigger) =>
        this.Add(new("Latency", Select(trigger), Delay: delay));

    /// <summary>Simulates random latency in a range with a probability per attempt.</summary>
    /// <example><code>chaos.InjectLatency(0.1, TimeSpan.Zero, TimeSpan.FromSeconds(2));</code></example>
    public HttpChaosBuilder InjectLatency(double probability, TimeSpan minimum, TimeSpan maximum) =>
        this.InjectLatency(minimum, maximum, t => t.Probability(probability));

    /// <summary>Simulates random latency in a range on selected matching attempts.</summary>
    /// <example><code>chaos.InjectLatency(TimeSpan.Zero, TimeSpan.FromSeconds(2), t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectLatency(TimeSpan minimum, TimeSpan maximum, Action<HttpChaosTrigger> trigger) =>
        this.Add(new("Latency", Select(trigger), Delay: minimum, Maximum: maximum));

    /// <summary>Simulates a rejection with an optional bearer challenge with a probability per attempt.</summary>
    /// <example><code>chaos.InjectAuthenticationFailure(0.1, HttpStatusCode.Forbidden, null);</code></example>
    public HttpChaosBuilder InjectAuthenticationFailure(double probability, HttpStatusCode status, string challenge) =>
        this.InjectAuthenticationFailure(status, challenge, t => t.Probability(probability));

    /// <summary>Simulates a rejection with an optional bearer challenge on selected matching attempts.</summary>
    /// <example><code>chaos.InjectAuthenticationFailure(HttpStatusCode.Forbidden, null, t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectAuthenticationFailure(HttpStatusCode status, string challenge, Action<HttpChaosTrigger> trigger) =>
        this.Add(new("AuthenticationFailure", Select(trigger), status, Challenge: challenge));

    /// <summary>Simulates a custom response with a probability per attempt.</summary>
    /// <example><code>chaos.InjectResponse(0.1, HttpStatusCode.OK, headers, body);</code></example>
    public HttpChaosBuilder InjectResponse(double probability, HttpStatusCode status, IReadOnlyDictionary<string, string> headers, string body) =>
        this.InjectResponse(status, headers, body, t => t.Probability(probability));

    /// <summary>Simulates a custom response on selected matching attempts.</summary>
    /// <example><code>chaos.InjectResponse(HttpStatusCode.OK, headers, body, t =&gt; t.First(2));</code></example>
    public HttpChaosBuilder InjectResponse(HttpStatusCode status, IReadOnlyDictionary<string, string> headers, string body, Action<HttpChaosTrigger> trigger) =>
        this.Add(new("Response", Select(trigger), status, Headers: headers?.ToDictionary(), Body: body));

    internal void Configure(IConfiguration section, IEnumerable<Action<HttpChaosBuilder>> overrides)
    {
        this.enabled = section?.GetValue<bool>("Enabled") == true;
        this.seed = section?.GetValue<int?>("Seed");
        foreach (var rule in section?.GetSection("Rules").GetChildren() ?? [])
        {
            var trigger = new HttpChaosTrigger { method = rule["Method"], path = rule["Path"] };
            var kind = rule["Trigger"] ?? rule["Trigger:Kind"] ?? (rule["Probability"] != null ? "Probability" : "Always");
            trigger.Set(kind, rule.GetValue<double?>("Probability") ?? rule.GetValue<double?>("Count") ??
                rule.GetValue<double?>("Trigger:Value") ?? (kind == "Always" ? 1 : -1));
            var type = rule["Type"];
            this.Add(new(type, trigger, rule.GetValue("StatusCode", type == "RateLimit" ? HttpStatusCode.TooManyRequests : default),
                rule.GetValue<TimeSpan?>("RetryAfter") ?? rule.GetValue<TimeSpan?>("Delay") ?? rule.GetValue<TimeSpan?>("Minimum"),
                rule.GetValue<TimeSpan?>("Maximum"), rule["Challenge"], rule.GetSection("Headers").Get<Dictionary<string, string>>(), rule["Body"]));
        }

        foreach (var configure in overrides)
        {
            configure(this);
        }

        if (this.rules.Any(r => r.Trigger.invalid || r.Trigger.kind == null ||
            r.Delay?.TotalMilliseconds is < 0 or > int.MaxValue || r.Maximum?.TotalMilliseconds > int.MaxValue || r.Maximum < r.Delay ||
            r.Type switch
            {
                "Latency" => r.Delay == null,
                "StatusCode" or "Response" => (int)r.Status is < 100 or > 599,
                "RateLimit" => r.Status != HttpStatusCode.TooManyRequests,
                "AuthenticationFailure" => r.Status is not (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden),
                "NetworkFailure" or "Timeout" => false,
                _ => true
            }))
        {
            throw new InvalidOperationException("Invalid simulation parameters.");
        }
    }

    private HttpChaosBuilder Add(Rule rule)
    {
        this.rules.Add(rule);
        return this;
    }

    private static HttpChaosTrigger Select(Action<HttpChaosTrigger> configure)
    {
        var trigger = new HttpChaosTrigger();
        configure(trigger);
        return trigger;
    }
}
