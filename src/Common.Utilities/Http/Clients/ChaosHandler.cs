// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using System.Net.Http.Headers;

/// <summary>Evaluates matching rules in order and advances every matching counter atomically.</summary>
/// <example><code>client.WithChaos(c =&gt; c.Enabled().InjectNetworkFailure(t =&gt; t.First(1)));</code></example>
public sealed class ChaosHandler
{
    private readonly Lock gate = new();
    private readonly Random random;
    private readonly HttpChaosBuilder.Rule[] rules;
    private readonly long[] counts;
    internal readonly bool enabled;

    internal ChaosHandler(HttpChaosBuilder options)
    {
        this.enabled = options.enabled;
        this.random = options.seed.HasValue ? new Random(options.seed.Value) : new Random();
        this.rules = options.rules.ToArray();
        this.counts = new long[this.rules.Length];
    }

    internal IReadOnlyList<string> Describe() => Array.AsReadOnly(this.rules.Select(rule =>
        $"{rule.Type} ({rule.Trigger.kind} {rule.Trigger.value})").ToArray());

    internal async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, HttpOperation operation, CancellationToken token)
    {
        if (!this.enabled || operation.purpose != RequestPurpose.Application)
        {
            return null;
        }

        var (rule, delay) = this.Select(request);
        if (rule == null)
        {
            return null;
        }

        operation.simulation = rule.Type;
        operation.simulations.Add(rule.Type);
        switch (rule.Type)
        {
            case "NetworkFailure":
                throw new HttpRequestException("Simulated network failure.");
            case "Latency":
                await Task.Delay(delay, operation.client.time, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                return null;
            case "Timeout":
                await Task.Delay(Timeout.InfiniteTimeSpan, operation.client.time, token).ConfigureAwait(false);
                throw new TimeoutException();
        }

        var response = new HttpResponseMessage(rule.Status) { RequestMessage = request };
        if (rule.Body != null)
        {
            response.Content = new StringContent(rule.Body);
        }

        if (rule.Type == "RateLimit" && rule.Delay.HasValue)
        {
            response.Headers.RetryAfter = new RetryConditionHeaderValue(rule.Delay.Value);
        }

        if (rule.Challenge != null)
        {
            response.Headers.TryAddWithoutValidation("WWW-Authenticate", rule.Challenge);
        }

        foreach (var (key, value) in rule.Headers ?? new Dictionary<string, string>())
        {
            if (!response.Headers.TryAddWithoutValidation(key, value))
            {
                response.Content.Headers.TryAddWithoutValidation(key, value);
            }
        }

        return response;
    }

    private (HttpChaosBuilder.Rule Rule, TimeSpan Delay) Select(HttpRequestMessage request)
    {
        lock (this.gate)
        {
            HttpChaosBuilder.Rule selected = null;
            for (var index = 0; index < this.rules.Length; ++index)
            {
                var rule = this.rules[index];
                var trigger = rule.Trigger;
                if ((trigger.method != null && !string.Equals(trigger.method, request.Method.Method, StringComparison.OrdinalIgnoreCase)) ||
                    (trigger.path != null && trigger.path != request.RequestUri.AbsolutePath))
                {
                    continue;
                }

                var count = ++this.counts[index];
                var fires = trigger.kind switch
                {
                    "First" => count <= trigger.value,
                    "Every" => count % (long)trigger.value == 0,
                    "Probability" => this.random.NextDouble() < trigger.value,
                    _ => true
                };
                if (fires)
                {
                    selected ??= rule;
                }
            }

            var delay = selected?.Delay ?? TimeSpan.Zero;
            if (selected?.Maximum is { } maximum)
            {
                delay += TimeSpan.FromTicks((long)((maximum - delay).Ticks * this.random.NextDouble()));
            }

            return (selected, delay);
        }
    }
}
