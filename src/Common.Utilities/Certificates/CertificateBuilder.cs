// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Primitives;

/// <summary>Defines one certificate source and the union of all consumers' requirements.</summary>
/// <example><code>certificates.Add("client", b => b.FromSecret("client-pfx").ForClientAuthentication());</code></example>
public sealed class CertificateBuilder
{
    internal readonly string name;
    internal readonly IConfiguration configuration;
    internal Source source;
    internal Password password;
    internal CertificateOwnership? ownership;
    internal CertificateLoadingMode mode;
    internal CertificateFailurePolicy policy;
    internal bool unique;
    internal bool strict;
    internal bool automatic = true;
    internal bool poll;
    internal bool chain;
    internal bool privateKey;
    internal X509KeyUsageFlags usage;
    internal X509RevocationMode revocation = X509RevocationMode.NoCheck;
    internal Func<IChangeToken> changeToken;
    internal TimeSpan timeout, retry, maximumRetry, debounce, interval, warning, critical;
    internal HashSet<string> consumers = new(StringComparer.OrdinalIgnoreCase);
    internal HashSet<CertificatePurpose> purposes = [];
    internal HashSet<string> ekus = [], subjects = [], issuers = [], thumbprints = [];
    internal List<Func<X509Certificate2, Result>> validators = [];
    internal string error;
    private Source configuredSource;
    private bool configurationConflict;
    private bool codeConflict;

    internal CertificateBuilder(string name, IConfiguration configuration)
    {
        this.name = name;
        this.configuration = configuration;
    }

    /// <summary>Observes a PFX, P12, CER, CRT or DER file.</summary>
    /// <example><code>builder.FromFile(path);</code></example>
    public CertificateBuilder FromFile(string path)
    {
        this.Select(new("File", path, Poll: true));
        return this;
    }

    /// <summary>Loads a PEM certificate and an optional separate key file.</summary>
    /// <example><code>builder.FromPemFile(path, keyPath);</code></example>
    public CertificateBuilder FromPemFile(string certificatePath, string privateKeyPath = null)
    {
        this.Select(new("PemFile", certificatePath, privateKeyPath, Poll: true));
        return this;
    }

    /// <summary>Looks up a subject in the selected store.</summary>
    /// <example><code>builder.FromStore("partner.example.org");</code></example>
    public CertificateBuilder FromStore(string subject, StoreName storeName = StoreName.My, StoreLocation location = StoreLocation.CurrentUser)
    {
        this.FromStore(storeName, location, X509FindType.FindBySubjectName, subject);
        return this;
    }

    /// <summary>Pins a thumbprint or selects a certificate by subject.</summary>
    /// <example><code>builder.FromStore(StoreName.My, StoreLocation.CurrentUser, X509FindType.FindByThumbprint, id);</code></example>
    public CertificateBuilder FromStore(StoreName storeName, StoreLocation location, X509FindType findType, string value)
    {
        this.Select(new("Store", value, Store: storeName, Location: location, Find: findType, Poll: true));
        return this;
    }

    /// <summary>Reads Base64 data or PEM text from an existing setting.</summary>
    /// <example><code>builder.FromConfiguration("Shipping:Certificate");</code></example>
    public CertificateBuilder FromConfiguration(string key)
    {
        this.Select(new("Configuration", key));
        return this;
    }

    /// <summary>Imports binary certificate bytes or PEM text from the active Secrets provider.</summary>
    /// <example><code>builder.FromSecret("shipping-pfx");</code></example>
    public CertificateBuilder FromSecret(string name)
    {
        this.Select(new("Secrets", name, Poll: true));
        return this;
    }

    /// <summary>Uses one fixed instance, borrowed by default.</summary>
    /// <example><code>builder.FromCertificate(certificate);</code></example>
    public CertificateBuilder FromCertificate(X509Certificate2 certificate)
    {
        this.Select(new("Memory", Certificate: certificate));
        return this;
    }

    /// <summary>Loads an owned candidate asynchronously using host services.</summary>
    /// <example><code>builder.FromFactory(LoadCertificateAsync);</code></example>
    public CertificateBuilder FromFactory(Func<IServiceProvider, CancellationToken, Task<Result<X509Certificate2>>> loader, string source = "Factory", bool poll = false)
    {
        this.Select(new(source == "AzureKeyVault" ? source : "Factory", Factory: loader, Poll: poll));
        return this;
    }

    /// <summary>Loads through a registered custom certificate source.</summary>
    /// <example><code>builder.FromProvider&lt;PartnerSource&gt;();</code></example>
    public CertificateBuilder FromProvider<TProvider>() where TProvider : class, ICertificateSource
    {
        this.Select(new("Provider", Provider: typeof(TProvider)));
        return this;
    }

    /// <summary>Specifies ownership of a supplied, factory or provider instance.</summary>
    /// <example><code>builder.WithOwnership(CertificateOwnership.Borrowed);</code></example>
    public CertificateBuilder WithOwnership(CertificateOwnership ownership)
    {
        this.ownership = ownership;
        return this;
    }

    /// <summary>Supplies a password directly in code.</summary>
    /// <example><code>builder.WithPassword(password);</code></example>
    public CertificateBuilder WithPassword(string password)
    {
        this.password = new(Literal: password, Configured: true);
        return this;
    }

    /// <summary>Resolves a password afresh on each attempt.</summary>
    /// <example><code>builder.WithPassword(ResolvePasswordAsync);</code></example>
    public CertificateBuilder WithPassword(Func<IServiceProvider, CancellationToken, Task<Result<string>>> resolver)
    {
        this.password = new(Resolver: resolver, Configured: true);
        return this;
    }

    /// <summary>Reads the referenced password setting at load time.</summary>
    /// <example><code>builder.WithPasswordFromConfiguration("Shipping:Password");</code></example>
    public CertificateBuilder WithPasswordFromConfiguration(string key)
    {
        this.password = new(Key: key, Configured: true);
        return this;
    }

    /// <summary>Resolves a separate text secret for each import.</summary>
    /// <example><code>builder.WithPasswordFromSecret("shipping-password");</code></example>
    public CertificateBuilder WithPasswordFromSecret(string name)
    {
        this.password = new(Secret: name, Configured: true);
        return this;
    }

    /// <summary>Uses passwordless loading, overriding a configured password reference.</summary>
    /// <example><code>builder.WithoutPassword();</code></example>
    public CertificateBuilder WithoutPassword()
    {
        this.password = default;
        return this;
    }

    /// <summary>Selects the latest eligible NotBefore value and rejects ties.</summary>
    /// <example><code>builder.PreferNewestValid();</code></example>
    public CertificateBuilder PreferNewestValid()
    {
        this.unique = false;
        return this;
    }

    /// <summary>Rejects multiple eligible store matches.</summary>
    /// <example><code>builder.RequireUnique();</code></example>
    public CertificateBuilder RequireUnique()
    {
        this.unique = true;
        return this;
    }

    /// <summary>Awaits one attempt before the host accepts requests.</summary>
    /// <example><code>builder.OnStartup();</code></example>
    public CertificateBuilder OnStartup()
    {
        this.mode = CertificateLoadingMode.OnStartup;
        return this;
    }

    /// <summary>Defers the first attempt until explicitly requested.</summary>
    /// <example><code>builder.OnDemand();</code></example>
    public CertificateBuilder OnDemand()
    {
        this.mode = CertificateLoadingMode.OnDemand;
        return this;
    }

    /// <summary>Schedules initial loading after host startup.</summary>
    /// <example><code>builder.InBackground();</code></example>
    public CertificateBuilder InBackground()
    {
        this.mode = CertificateLoadingMode.InBackground;
        return this;
    }

    /// <summary>Degrades readiness while this name has no usable certificate.</summary>
    /// <example><code>builder.Optional();</code></example>
    public CertificateBuilder Optional()
    {
        this.policy = CertificateFailurePolicy.Optional;
        return this;
    }

    /// <summary>Makes an unavailable certificate unhealthy.</summary>
    /// <example><code>builder.Required();</code></example>
    public CertificateBuilder Required()
    {
        this.policy = CertificateFailurePolicy.Required;
        return this;
    }

    /// <summary>Blocks new leases after a failed check until recovery.</summary>
    /// <example><code>builder.FailOnReloadError();</code></example>
    public CertificateBuilder FailOnReloadError(bool enabled = true)
    {
        this.strict = enabled;
        return this;
    }

    /// <summary>Enables supported notifications and fallback checks.</summary>
    /// <example><code>builder.ReloadOnChange();</code></example>
    public CertificateBuilder ReloadOnChange()
    {
        this.automatic = true;
        return this;
    }

    /// <summary>Subscribes to a factory or custom provider notification.</summary>
    /// <example><code>builder.ReloadOnChange(provider.GetReloadToken);</code></example>
    public CertificateBuilder ReloadOnChange(Func<IChangeToken> changeToken)
    {
        this.automatic = true;
        this.changeToken = changeToken;
        return this;
    }

    /// <summary>Sets a per-name fallback interval, including for factories.</summary>
    /// <example><code>builder.ReloadEvery(TimeSpan.FromMinutes(10));</code></example>
    public CertificateBuilder ReloadEvery(TimeSpan interval)
    {
        this.automatic = true;
        this.interval = interval;
        this.poll = true;
        return this;
    }

    /// <summary>Disables replacement checks while retaining date monitoring.</summary>
    /// <example><code>builder.DisableAutoReload();</code></example>
    public CertificateBuilder DisableAutoReload()
    {
        this.automatic = false;
        return this;
    }

    /// <summary>Overrides the load and validation budget.</summary>
    /// <example><code>builder.WithLoadTimeout(TimeSpan.FromSeconds(30));</code></example>
    public CertificateBuilder WithLoadTimeout(TimeSpan timeout)
    {
        this.timeout = timeout;
        return this;
    }

    /// <summary>Overrides retry bounds.</summary>
    /// <example><code>builder.WithRetryDelay(TimeSpan.FromSeconds(5), TimeSpan.FromMinutes(5));</code></example>
    public CertificateBuilder WithRetryDelay(TimeSpan initial, TimeSpan maximum)
    {
        this.retry = initial;
        this.maximumRetry = maximum;
        return this;
    }

    /// <summary>Overrides the warning threshold.</summary>
    /// <example><code>builder.WarnBeforeExpiration(TimeSpan.FromDays(45));</code></example>
    public CertificateBuilder WarnBeforeExpiration(TimeSpan duration)
    {
        this.warning = duration;
        return this;
    }

    /// <summary>Overrides the critical threshold.</summary>
    /// <example><code>builder.CriticalBeforeExpiration(TimeSpan.FromDays(10));</code></example>
    public CertificateBuilder CriticalBeforeExpiration(TimeSpan duration)
    {
        this.critical = duration;
        return this;
    }

    /// <summary>Declares a consuming integration for diagnostics.</summary>
    /// <example><code>builder.UsedBy("HttpClients:partner");</code></example>
    public CertificateBuilder UsedBy(string consumer)
    {
        if (!string.IsNullOrWhiteSpace(consumer)) { this.consumers.Add(consumer); }

        return this;
    }

    /// <summary>Adds usage requirements without removing earlier declarations.</summary>
    /// <example><code>builder.ForPurpose(CertificatePurpose.Signing);</code></example>
    public CertificateBuilder ForPurpose(CertificatePurpose purpose)
    {
        this.purposes.Add(purpose);
        return this;
    }

    /// <summary>Requires a signing key.</summary>
    /// <example><code>builder.ForSigning();</code></example>
    public CertificateBuilder ForSigning()
    {
        this.ForPurpose(CertificatePurpose.Signing);
        return this;
    }

    /// <summary>Requires a private key suitable for mutual TLS.</summary>
    /// <example><code>builder.ForClientAuthentication();</code></example>
    public CertificateBuilder ForClientAuthentication()
    {
        this.ForPurpose(CertificatePurpose.ClientAuthentication);
        return this;
    }

    /// <summary>Requires a server authentication key.</summary>
    /// <example><code>builder.ForServerAuthentication();</code></example>
    public CertificateBuilder ForServerAuthentication()
    {
        this.ForPurpose(CertificatePurpose.ServerAuthentication);
        return this;
    }

    /// <summary>Restricts this material to decryption of previously protected keys.</summary>
    /// <example><code>builder.ForHistoricalDecryption();</code></example>
    public CertificateBuilder ForHistoricalDecryption()
    {
        this.ForPurpose(CertificatePurpose.HistoricalDecryption);
        return this;
    }

    /// <summary>Requires a private key in the actual supplied material.</summary>
    /// <example><code>builder.RequirePrivateKey();</code></example>
    public CertificateBuilder RequirePrivateKey()
    {
        this.privateKey = true;
        return this;
    }

    /// <summary>Adds required key usage flags when a key usage restriction exists.</summary>
    /// <example><code>builder.RequireKeyUsage(X509KeyUsageFlags.DigitalSignature);</code></example>
    public CertificateBuilder RequireKeyUsage(X509KeyUsageFlags usage)
    {
        this.usage |= usage;
        return this;
    }

    /// <summary>Adds a required usage object identifier when an EKU restriction exists.</summary>
    /// <example><code>builder.RequireExtendedKeyUsage("1.3.6.1.5.5.7.3.2");</code></example>
    public CertificateBuilder RequireExtendedKeyUsage(string oid)
    {
        this.ekus.Add(oid);
        return this;
    }

    /// <summary>Requires the exact subject distinguished name.</summary>
    /// <example><code>builder.RequireSubject("CN=partner");</code></example>
    public CertificateBuilder RequireSubject(string subject)
    {
        this.subjects.Add(subject);
        return this;
    }

    /// <summary>Requires the exact issuer distinguished name.</summary>
    /// <example><code>builder.RequireIssuer("CN=partner-ca");</code></example>
    public CertificateBuilder RequireIssuer(string issuer)
    {
        this.issuers.Add(issuer);
        return this;
    }

    /// <summary>Requires the exact public fingerprint.</summary>
    /// <example><code>builder.RequireThumbprint(thumbprint);</code></example>
    public CertificateBuilder RequireThumbprint(string thumbprint)
    {
        this.thumbprints.Add(thumbprint);
        return this;
    }

    /// <summary>Checks chain trust with the operating system roots.</summary>
    /// <example><code>builder.RequireTrustedChain();</code></example>
    public CertificateBuilder RequireTrustedChain()
    {
        this.chain = true;
        return this;
    }

    /// <summary>Enables chain verification and a revocation policy.</summary>
    /// <example><code>builder.WithRevocationCheck(X509RevocationMode.Offline);</code></example>
    public CertificateBuilder WithRevocationCheck(X509RevocationMode mode = X509RevocationMode.Online)
    {
        this.chain = true;
        this.revocation = mode;
        return this;
    }

    /// <summary>Adds a custom check, reporting only its ordinal on failure.</summary>
    /// <example><code>builder.Validate(CheckPartnerIdentity);</code></example>
    public CertificateBuilder Validate(Func<X509Certificate2, Result> validator)
    {
        this.validators.Add(validator);
        return this;
    }

    internal void Configure(IConfigurationSection registration)
    {
        if (registration["Password"] != null)
        {
            this.error = "InlinePasswordRejected";
            return;
        }

        var resolved = IntegrationSettings.Resolve(new Settings(), registration);
        if (resolved.IsFailure)
        {
            this.error = "InvalidCertificateConfiguration";
            return;
        }

        var options = resolved.Value;
        this.mode = options.LoadingMode ?? this.mode;
        this.policy = options.FailurePolicy ?? this.policy;
        this.unique = options.RequireUnique ?? this.unique;
        this.strict = options.FailOnReloadError ?? this.strict;
        this.automatic = options.AutoReload ?? this.automatic;
        this.privateKey |= options.RequirePrivateKey == true;
        this.chain |= options.RequireTrustedChain == true;
        this.usage |= options.KeyUsage ?? X509KeyUsageFlags.None;
        if (options.RevocationMode.HasValue) { this.WithRevocationCheck(options.RevocationMode.Value); }

        if (options.RequireSubject != null) { this.RequireSubject(options.RequireSubject); }

        if (options.RequireIssuer != null) { this.RequireIssuer(options.RequireIssuer); }

        if (options.RequireThumbprint != null) { this.RequireThumbprint(options.RequireThumbprint); }

        this.purposes.UnionWith(options.Purposes ?? []);
        this.ekus.UnionWith(options.ExtendedKeyUsage ?? []);
        this.warning = options.WarnBeforeExpiration ?? this.warning;
        this.critical = options.CriticalBeforeExpiration ?? this.critical;
        this.timeout = options.LoadTimeout ?? this.timeout;
        this.retry = options.InitialRetryDelay ?? this.retry;
        this.maximumRetry = options.MaximumRetryDelay ?? this.maximumRetry;
        this.debounce = options.FileDebounce ?? this.debounce;
        this.interval = options.ReloadInterval ?? this.interval;
        if (options.PasswordKey != null && options.PasswordSecretName != null) { this.error = "PasswordConflict"; }

        if (options.PasswordKey != null) { this.WithPasswordFromConfiguration(options.PasswordKey); }

        if (options.PasswordSecretName != null) { this.WithPasswordFromSecret(options.PasswordSecretName); }

        var candidate = options.Source?.ToUpperInvariant() switch
        {
            null => default,
            "FILE" => new Source("File", options.Path, Poll: true),
            "PEM" or "PEMFILE" => new Source("PemFile", options.Path, options.KeyPath, Poll: true),
            "SECRET" or "SECRETS" => new Source("Secrets", options.SecretName, Poll: true),
            "CONFIGURATION" => new Source("Configuration", options.ConfigurationKey ?? options.Key),
            "STORE" => new Source("Store", options.Thumbprint ?? options.Subject,
                Store: options.StoreName ?? StoreName.My,
                Location: options.StoreLocation ?? StoreLocation.CurrentUser,
                Find: options.Thumbprint != null ? X509FindType.FindByThumbprint : X509FindType.FindBySubjectName, Poll: true),
            "AZUREKEYVAULT" => new Source("AzureKeyVault", options.CertificateName ?? options.Name ?? this.name, options.Version,
                Poll: string.IsNullOrEmpty(options.Version), Vault: options.VaultUri ?? options.Vault,
                Identity: (options.Identity, options.ClientId, options.CredentialName)),
            _ => new Source("Unknown")
        };
        if (candidate.Kind != null)
        {
            this.configurationConflict |= this.configuredSource.Kind != null && !this.configuredSource.Equals(candidate);
            this.configuredSource = candidate;
        }
    }

    internal CertificateBuilder Snapshot()
    {
        if (this.codeConflict || (this.source.Kind is null && this.configurationConflict))
        {
            this.error = "CertificateSourceConflict";
        }

        if (this.source.Kind == null) { this.source = this.configuredSource; }

        if (this.source.Kind == null) { this.error ??= "CertificateSourceMissing"; }

        if (this.source.Kind is "Unknown"
            || (this.source.Kind is "Store" or "File" or "PemFile" or "Configuration" or "Secrets" && string.IsNullOrWhiteSpace(this.source.Input))
            || (this.source.Kind == "Store" && this.source.Find is not (X509FindType.FindBySubjectName or X509FindType.FindBySubjectDistinguishedName or X509FindType.FindByThumbprint))
            || this.critical < TimeSpan.Zero || this.warning < this.critical
            || this.retry <= TimeSpan.Zero || this.maximumRetry < this.retry
            || this.timeout <= TimeSpan.Zero || this.interval <= TimeSpan.Zero || this.debounce < TimeSpan.Zero
            || this.timeout.TotalMilliseconds >= uint.MaxValue || this.debounce.TotalMilliseconds >= uint.MaxValue
            || this.maximumRetry.TotalMilliseconds >= uint.MaxValue || this.interval.TotalMilliseconds >= uint.MaxValue
            || !Enum.IsDefined(this.mode) || !Enum.IsDefined(this.policy) || this.purposes.Any(p => !Enum.IsDefined(p)))
        {
            this.error ??= "InvalidCertificateConfiguration";
        }

        if (this.source.Kind is not ("File" or "PemFile" or "Configuration" or "Secrets"))
        {
            // A code-supplied source must not read the displaced file's password reference.
            this.password = default;
        }

        if (this.source.Kind == "Memory") { this.automatic = false; }

        if (this.source.Kind is not ("Memory" or "Factory" or "Provider")) { this.ownership = CertificateOwnership.Owned; }

        this.ownership ??= this.source.Kind == "Memory" ? CertificateOwnership.Borrowed : CertificateOwnership.Owned;
        this.poll |= this.source.Poll || this.password.Secret != null;
        if (this.purposes.Contains(CertificatePurpose.HistoricalDecryption)
            && this.purposes.Any(x => x is not (CertificatePurpose.Decryption or CertificatePurpose.HistoricalDecryption)))
        {
            this.error = "ConflictingHistoricalUse";
        }

        foreach (var purpose in this.purposes)
        {
            this.privateKey |= purpose is not (CertificatePurpose.SignatureValidation or CertificatePurpose.Encryption or CertificatePurpose.CertificateAuthority);
            if (purpose is CertificatePurpose.Signing or CertificatePurpose.SignatureValidation or CertificatePurpose.ClientAuthentication)
            {
                this.usage |= X509KeyUsageFlags.DigitalSignature;
            }

            if (purpose == CertificatePurpose.ClientAuthentication) { this.ekus.Add("1.3.6.1.5.5.7.3.2"); }

            if (purpose == CertificatePurpose.ServerAuthentication) { this.ekus.Add("1.3.6.1.5.5.7.3.1"); }
        }

        var snapshot = (CertificateBuilder)this.MemberwiseClone();
        snapshot.purposes = [.. this.purposes];
        snapshot.consumers = [.. this.consumers];
        snapshot.subjects = [.. this.subjects];
        snapshot.issuers = [.. this.issuers];
        snapshot.thumbprints = [.. this.thumbprints];
        snapshot.ekus = [.. this.ekus];
        snapshot.validators = [.. this.validators];
        return snapshot;
    }

    private void Select(Source candidate)
    {
        this.codeConflict |= this.source.Kind != null &&
            (!ReferenceEquals(this.source.Certificate, candidate.Certificate) || !this.source.Equals(candidate));
        this.source = candidate;
    }

    internal readonly record struct Source(
        string Kind,
        string Input = null,
        string KeyPath = null,
        X509Certificate2 Certificate = null,
        StoreName Store = default,
        StoreLocation Location = default,
        X509FindType Find = default,
        Func<IServiceProvider, CancellationToken, Task<Result<X509Certificate2>>> Factory = null,
        Type Provider = null,
        bool Poll = false,
        string Vault = null,
        (string Kind, string ClientId, string CredentialName) Identity = default);

    internal readonly record struct Password(
        string Literal = null,
        string Key = null,
        string Secret = null,
        Func<IServiceProvider, CancellationToken, Task<Result<string>>> Resolver = null,
        bool Configured = false)
    {
        /// <summary>Suppresses the credential and resolver when formatting this input.</summary>
        /// <example><code>var safe = password.ToString();</code></example>
        public override string ToString() => "[redacted]";
    }

    private sealed record Settings(
        string Source = null, string Path = null, string KeyPath = null, string Key = null, string ConfigurationKey = null,
        string SecretName = null, string PasswordSecretName = null, string PasswordKey = null,
        string Thumbprint = null, string Subject = null, StoreName? StoreName = null, StoreLocation? StoreLocation = null,
        string Name = null, string Version = null, string VaultUri = null, string Vault = null, string CertificateName = null,
        string Identity = null, string ClientId = null, string CredentialName = null,
        CertificateLoadingMode? LoadingMode = null, CertificateFailurePolicy? FailurePolicy = null,
        bool? RequireUnique = null, bool? FailOnReloadError = null, bool? AutoReload = null,
        bool? RequirePrivateKey = null, bool? RequireTrustedChain = null, X509RevocationMode? RevocationMode = null,
        string RequireSubject = null, string RequireIssuer = null, string RequireThumbprint = null,
        X509KeyUsageFlags? KeyUsage = null, HashSet<string> ExtendedKeyUsage = null, HashSet<CertificatePurpose> Purposes = null,
        TimeSpan? WarnBeforeExpiration = null, TimeSpan? CriticalBeforeExpiration = null, TimeSpan? LoadTimeout = null,
        TimeSpan? InitialRetryDelay = null, TimeSpan? MaximumRetryDelay = null, TimeSpan? FileDebounce = null, TimeSpan? ReloadInterval = null);
}
