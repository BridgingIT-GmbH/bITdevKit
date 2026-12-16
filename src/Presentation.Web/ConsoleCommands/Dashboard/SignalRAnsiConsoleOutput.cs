// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Presentation.Web.ConsoleCommands.Dashboard;

using System.IO;
using System.Text;
using BridgingIT.DevKit.Presentation.Web.Dashboard;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Spectre.Console;

/// <summary>
/// Spectre.Console output adapter that writes ANSI text to SignalR.
/// </summary>
/// <example>
/// <code>
/// var output = new SignalRAnsiConsoleOutput(sendAsync, 120, 32, token);
/// </code>
/// </example>
public sealed class SignalRAnsiConsoleOutput : IAnsiConsoleOutput, ISecretsConsoleClient
{
    private readonly SignalRTextWriter writer;

    /// <summary>
    /// Initializes a new instance of the <see cref="SignalRAnsiConsoleOutput" /> class.
    /// </summary>
    public SignalRAnsiConsoleOutput(
        Func<string, CancellationToken, Task> sendAsync,
        int width,
        int height,
        CancellationToken cancellationToken)
    {
        this.writer = new SignalRTextWriter(sendAsync, cancellationToken);
        this.Width = width;
        this.Height = height;
    }

    /// <summary>Gets the browser request used to check dashboard policies.</summary>
    /// <example><code>var user = output.Request?.User;</code></example>
    public HttpContext Request { get; init; }

    /// <summary>Gets the invoking browser's private SignalR channel.</summary>
    /// <example><code>await output.Caller.SendAsync("console.ready");</code></example>
    public ISingleClientProxy Caller { get; init; }

    /// <inheritdoc />
    /// <example><code>var allowed = await output.AuthorizeAsync(management: true);</code></example>
    public async Task<bool> AuthorizeAsync(bool management)
    {
        if (this.Request == null || this.Caller == null)
        {
            return false;
        }

        var hasPage = this.Request.RequestServices.GetServices<IntegrationDashboardRegistration>().Any(r => r.Feature == "secrets");
        return (!hasPage || await IntegrationDashboardRegistration.CanReadSecretsAsync(this.Request))
            && (!management || await IntegrationDashboardRegistration.CanManageAsync(this.Request, "secrets"));
    }

    /// <inheritdoc />
    /// <example><code>var value = await output.ReadSecretAsync("shipping-key", token);</code></example>
    public Task<string> ReadSecretAsync(string name, CancellationToken token) =>
        this.Caller.InvokeAsync<string>("console.readSecret", name, token);

    /// <inheritdoc />
    /// <example><code>await output.DownloadKeyAsync(key, token);</code></example>
    public Task DownloadKeyAsync(string key, CancellationToken token) =>
        this.Caller.SendAsync("console.downloadKey", key, token);

    /// <inheritdoc />
    public TextWriter Writer => this.writer;

    /// <inheritdoc />
    public bool IsTerminal => true;

    /// <inheritdoc />
    public int Width { get; }

    /// <inheritdoc />
    public int Height { get; }

    /// <inheritdoc />
    public void SetEncoding(Encoding encoding)
    {
    }
}
