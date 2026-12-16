namespace BridgingIT.DevKit.Application.Notifications;

/// <summary>
/// Configures the SMTP connection and default sender identity used by <see cref="SmtpNotificationTransport" />.
/// </summary>
/// <example>
/// <code>
/// var settings = new SmtpSettings()
///     .Credentials("smtp-user", "smtp-password")
///     .Sender("Reservations", "noreply@example.com");
/// </code>
/// </example>
public class SmtpSettings
{
    /// <summary>The explicit encryption mode for the SMTP connection.</summary>
    /// <example><code>settings.ConnectionMode = SmtpConnectionMode.ImplicitTls;</code></example>
    public SmtpConnectionMode ConnectionMode { get; set; } = SmtpConnectionMode.StartTls;

    /// <summary>The optional bounce address used in the SMTP envelope.</summary>
    /// <example><code>settings.EnvelopeSender = "bounces@example.com";</code></example>
    public string EnvelopeSender { get; set; }

    /// <summary>Overrides the shared timeout for SMTP attempts.</summary>
    /// <example><code>settings.AttemptTimeout = TimeSpan.FromSeconds(20);</code></example>
    public TimeSpan? AttemptTimeout { get; set; }

    /// <summary>Uses the registered OAuth2 token provider to authenticate.</summary>
    /// <example><code>settings.UseOAuth2 = true;</code></example>
    public bool UseOAuth2 { get; set; }

    /// <summary>Names the access token used by the built-in SMTP OAuth2 provider.</summary>
    /// <example><code>settings.AccessTokenName = "mail-delivery";</code></example>
    public string AccessTokenName { get; set; }

    /// <summary>Names the client certificate to present on each TLS connection.</summary>
    /// <example><code>settings.ClientCertificateName = "relay-client";</code></example>
    public string ClientCertificateName { get; set; }

    /// <summary>Names the secret containing the SMTP password for a new session.</summary>
    /// <example><code>settings.PasswordSecretName = "relay-password";</code></example>
    public string PasswordSecretName { get; set; }

    /// <summary>Requires an authenticated SMTP session over TLS with nonblank credentials.</summary>
    /// <example><code>settings.RequireAuthentication = true;</code></example>
    public bool RequireAuthentication { get; set; }

    /// <summary>
    /// Gets or sets the SMTP server host name.
    /// </summary>
    public string Host { get; set; }

    /// <summary>
    /// Gets or sets the SMTP server port.
    /// </summary>
    public int Port { get; set; } = 587;

    /// <summary>
    /// Gets or sets the SMTP user name.
    /// </summary>
    public string Username { get; set; }

    /// <summary>
    /// Gets or sets the SMTP password.
    /// </summary>
    public string Password { get; set; }

    /// <summary>
    /// Gets or sets the default sender display name.
    /// </summary>
    public string SenderName { get; set; }

    /// <summary>
    /// Gets or sets the default sender email address.
    /// </summary>
    public string SenderAddress { get; set; }

    /// <summary>
    /// Sets the SMTP credentials.
    /// </summary>
    /// <param name="username">The SMTP user name.</param>
    /// <param name="password">The SMTP password.</param>
    /// <returns>The current settings instance.</returns>
    public SmtpSettings Credentials(string username, string password)
    {
        this.Username = username;
        this.Password = password;
        return this;
    }

    /// <summary>
    /// Sets the default sender identity used when a message does not override it.
    /// </summary>
    /// <param name="name">The sender display name.</param>
    /// <param name="address">The sender email address.</param>
    /// <returns>The current settings instance.</returns>
    public SmtpSettings Sender(string name, string address)
    {
        this.SenderName = name;
        this.SenderAddress = address;
        return this;
    }
}
