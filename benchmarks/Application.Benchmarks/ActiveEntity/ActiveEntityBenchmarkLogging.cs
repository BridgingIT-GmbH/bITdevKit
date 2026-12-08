// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Benchmarks.ActiveEntity;

using BridgingIT.DevKit.Domain;
using Microsoft.Extensions.Logging;

/// <summary>Enables ActiveEntity logging with an in-process sink that formats and counts messages.</summary>
/// <example><code>var context = lease.Context&lt;MaintenanceTicket, MaintenanceTicketId&gt;(logging.Behavior);</code></example>
public sealed class ActiveEntityBenchmarkLogging : ILoggerFactory
{
    private readonly CaptureLogger logger = new();

    /// <summary>Creates a sink and the operation behavior that writes to it.</summary>
    /// <example><code>using var logging = new ActiveEntityBenchmarkLogging();</code></example>
    public ActiveEntityBenchmarkLogging() => this.Behavior = new(this);

    /// <summary>Gets the instance shared by all scopes in the logged benchmark case.</summary>
    /// <example><code>var behavior = logging.Behavior;</code></example>
    public ActiveEntityLoggingBehavior<MaintenanceTicket> Behavior { get; }

    /// <summary>Gets the number of captured operations.</summary>
    /// <example><code>var operations = logging.Count;</code></example>
    public int Count => this.logger.Count;

    /// <inheritdoc />
    public ILogger CreateLogger(string categoryName) => this.logger;

    /// <inheritdoc />
    public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException("The benchmark uses a single in-process sink.");

    /// <inheritdoc />
    public void Dispose() { }

    private sealed class CaptureLogger : ILogger
    {
        public int Count { get; private set; }

        public IDisposable BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Debug and < LogLevel.None;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception exception, Func<TState, Exception, string> formatter)
        {
            if (!string.IsNullOrEmpty(formatter(state, exception)))
            {
                this.Count++;
            }
        }
    }
}
