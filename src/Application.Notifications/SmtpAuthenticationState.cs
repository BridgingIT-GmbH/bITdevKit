namespace BridgingIT.DevKit.Application.Notifications;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;

/// <summary>Shares the last completed SMTP authentication outcome across delivery and readiness scopes.</summary>
/// <example><code>var result = state.ReadHealth();</code></example>
public sealed class SmtpAuthenticationState
{
    private HealthCheckResult? lastAuthentication;
    private readonly Lock sync = new();

    /// <summary>Checks the effective relay policy without resolving any credential.</summary>
    /// <example><code>var state = new SmtpAuthenticationState(settings, services);</code></example>
    public SmtpAuthenticationState(SmtpSettings settings, IServiceProvider services = null, bool useBuiltInTokens = false)
    {
        this.IsManaged = settings.AccessTokenName is not null || settings.PasswordSecretName is not null || settings.ClientCertificateName is not null;
        var oauth = settings.UseOAuth2 || settings.AccessTokenName is not null;
        var hasUsername = !string.IsNullOrWhiteSpace(settings.Username);
        var registrations = services?.GetService<IServiceProviderIsService>();

        if ((settings.RequireAuthentication || settings.ClientCertificateName is not null) && settings.ConnectionMode == SmtpConnectionMode.Plaintext)
        {
            this.ConfigurationError = "SMTP requires TLS for this authentication policy.";
        }
        else if ((oauth || settings.PasswordSecretName is not null) && !hasUsername ||
            settings.RequireAuthentication && settings.ClientCertificateName is null && !hasUsername)
        {
            this.ConfigurationError = "The SMTP authentication identity is required.";
        }
        else if (settings.RequireAuthentication && hasUsername && !oauth && settings.PasswordSecretName is null && string.IsNullOrWhiteSpace(settings.Password))
        {
            this.ConfigurationError = "SMTP requires a nonblank password.";
        }
        else if (settings.ClientCertificateName is not null && registrations?.IsService(typeof(ICertificateProvider)) == false ||
            settings.PasswordSecretName is not null && registrations?.IsService(typeof(ISecretProvider)) == false ||
            useBuiltInTokens && registrations?.IsService(typeof(IAccessTokenProvider)) == false)
        {
            this.ConfigurationError = "The SMTP credential provider is missing.";
        }
        else if (useBuiltInTokens && services?.GetService<IAccessTokenStatusProvider>() is { } tokens)
        {
            var status = tokens.GetStatus(settings.AccessTokenName);
            if (status.IsFailure || !status.Value.Enabled || status.Value.State == "Configuration error" ||
                settings.RequireAuthentication && (status.Value.UsesHttp || status.Value.IgnoreServerCertificateValidation) ||
                status.Value.CertificateBound && !string.Equals(status.Value.CertificateName, settings.ClientCertificateName, StringComparison.OrdinalIgnoreCase))
            {
                this.ConfigurationError = "The SMTP access token registration is unavailable or incompatible.";
            }
        }
        else if (useBuiltInTokens && settings.RequireAuthentication)
        {
            this.ConfigurationError = "The SMTP access token policy could not be verified.";
        }
    }

    /// <summary>Gets whether readiness must use observations only.</summary>
    /// <example><code>if (state.IsManaged) return state.ReadHealth();</code></example>
    public bool IsManaged { get; }

    /// <summary>Gets the safe policy error that blocks delivery, or null for a usable configuration.</summary>
    /// <example><code>var blocked = state.ConfigurationError is not null;</code></example>
    public string ConfigurationError { get; }

    /// <summary>Reads the most recent relay authentication result without opening a connection.</summary>
    /// <example><code>var status = state.ReadHealth().Status;</code></example>
    public HealthCheckResult ReadHealth()
    {
        if (this.ConfigurationError is not null)
        {
            return HealthCheckResult.Unhealthy(this.ConfigurationError);
        }

        lock (this.sync)
        {
            return this.lastAuthentication ?? HealthCheckResult.Healthy(
                "SMTP authentication has not been tested.", new Dictionary<string, object> { ["authentication"] = "Not tested" });
        }
    }

    internal void Record(bool succeeded)
    {
        var data = new Dictionary<string, object>
        {
            ["authentication"] = succeeded ? HealthStatus.Healthy : HealthStatus.Unhealthy
        };
        lock (this.sync)
        {
            this.lastAuthentication = succeeded
                ? HealthCheckResult.Healthy("SMTP authentication succeeded.", data)
                : HealthCheckResult.Unhealthy("SMTP authentication failed.", data: data);
        }
    }
}

/// <summary>Adapts named application tokens to the SMTP OAuth2 provider contract.</summary>
/// <example><code>email.WithAccessToken("mail-delivery");</code></example>
public sealed class ManagedSmtpTokenProvider(SmtpSettings settings, SmtpAuthenticationState state, IAccessTokenProvider tokens = null)
    : INotificationSmtpTokenProvider
{
    /// <inheritdoc />
    /// <example><code>var credential = await provider.GetAccessTokenAsync(cancellationToken);</code></example>
    public Task<string> GetAccessTokenAsync(CancellationToken cancellationToken) =>
        this.GetAccessTokenAsync(null, cancellationToken);

    internal async Task<string> GetAccessTokenAsync(CertificateLease lease, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (tokens is not null && state.ConfigurationError is null)
        {
            try
            {
                var result = await tokens.GetAsync(settings.AccessTokenName, cancellationToken).ConfigureAwait(false);
                if (result.IsSuccess && result.Value.TryMatch(lease) && !string.IsNullOrWhiteSpace(result.Value.Value))
                {
                    return result.Value.Value;
                }
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                // Do not propagate provider-specific details through the string-based SMTP interface.
            }
        }

        throw new InvalidOperationException("The SMTP OAuth2 credential is unavailable.");
    }
}
