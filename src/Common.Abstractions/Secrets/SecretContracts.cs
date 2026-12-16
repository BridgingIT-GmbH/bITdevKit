// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Diagnostics;
using System.Text;

/// <summary>Describes a version without disclosing its contents. Revision is an opaque edit token.</summary>
/// <example><code>var info = new SecretInfo("shipping-key", Version: "1");</code></example>
public sealed record SecretInfo(
    string Name,
    string Version = null,
    string Revision = null,
    bool IsSecret = true,
    bool IsBinary = false,
    string ContentType = null,
    string Description = null,
    bool Enabled = true,
    DateTimeOffset? ExpiresAt = null,
    DateTimeOffset? CreatedAt = null,
    DateTimeOffset? UpdatedAt = null,
    DateTimeOffset? DeletedAt = null,
    DateTimeOffset? RecoverUntil = null,
    bool IsCurrent = true);

/// <summary>Holds the exact bytes of a secret version. Text uses UTF-8.</summary>
/// <example><code>var entry = SecretRecord.FromText("shipping-key", apiKey);</code></example>
[DebuggerDisplay("[redacted]")]
public sealed class SecretRecord
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private readonly byte[] data;

    /// <summary>Copies the supplied bytes and keeps the version metadata.</summary>
    /// <example><code>var entry = new SecretRecord(info, bytes);</code></example>
    public SecretRecord(SecretInfo info, ReadOnlyMemory<byte> value)
    {
        this.Info = info ?? throw new ArgumentNullException(nameof(info));
        this.data = value.ToArray();
    }

    /// <summary>Gets the version metadata.</summary>
    /// <example><code>var version = entry.Info.Version;</code></example>
    public SecretInfo Info { get; }

    /// <summary>Returns a copy owned by the caller.</summary>
    /// <example><code>var bytes = entry.Reveal();</code></example>
    public byte[] Reveal() => this.data.ToArray();

    /// <summary>Creates a UTF-8 text value without trimming whitespace.</summary>
    /// <example><code>var entry = SecretRecord.FromText("shipping-key", apiKey);</code></example>
    public static SecretRecord FromText(string name, string value, bool isSecret = true) =>
        new(new SecretInfo(name, IsSecret: isSecret), Encoding.UTF8.GetBytes(value));

    /// <inheritdoc />
    /// <example><code>var safe = entry.ToString();</code></example>
    public override string ToString() => "[redacted]";

    /// <summary>Checks that a text value is valid UTF-8. Binary values have no text encoding requirement.</summary>
    /// <example><code>var valid = record.HasValidEncoding();</code></example>
    public bool HasValidEncoding()
    {
        if (this.Info.IsBinary)
        {
            return true;
        }

        try
        {
            _ = StrictUtf8.GetCharCount(this.data);
            return true;
        }
        catch (DecoderFallbackException)
        {
            return false;
        }
    }

    /// <summary>Gets the number of bytes without copying the contents.</summary>
    /// <example><code>var length = record.GetSize();</code></example>
    public int GetSize() => this.data.Length;

    /// <summary>Reveals the contents as strict UTF-8 for a text consumer.</summary>
    /// <example><code>var value = record.RevealText();</code></example>
    public string RevealText() => StrictUtf8.GetString(this.data);
}

/// <summary>Represents one current text value. Output is redacted by default.</summary>
/// <example><code>var text = result.Value.Reveal();</code></example>
[DebuggerDisplay("[redacted]")]
public sealed class SecretValue(SecretRecord record)
{
    /// <summary>Gets metadata about the resolved version.</summary>
    /// <example><code>var version = value.Info.Version;</code></example>
    public SecretInfo Info => record.Info;

    /// <summary>Returns the exact text to a credential consumer.</summary>
    /// <example><code>var credential = value.Reveal();</code></example>
    public string Reveal() => record.RevealText();

    /// <summary>Returns text classified as public, or a redaction marker.</summary>
    /// <example><code>var label = value.GetDisplayValue();</code></example>
    public string GetDisplayValue() => this.Info.IsSecret || this.Info.IsBinary ? this.ToString() : this.Reveal();

    /// <inheritdoc />
    /// <example><code>var safe = value.ToString();</code></example>
    public override string ToString() => "[redacted]";
}

/// <summary>Exposes binary data only through an explicit copy.</summary>
/// <example><code>var pfx = result.Value.Reveal();</code></example>
[DebuggerDisplay("[redacted]")]
public sealed class BinarySecretValue(SecretRecord record)
{
    /// <summary>Gets metadata about the resolved version.</summary>
    /// <example><code>var type = value.Info.ContentType;</code></example>
    public SecretInfo Info => record.Info;

    /// <summary>Returns an independent byte array.</summary>
    /// <example><code>var bytes = value.Reveal();</code></example>
    public byte[] Reveal() => record.Reveal();

    /// <inheritdoc />
    /// <example><code>var safe = value.ToString();</code></example>
    public override string ToString() => "[redacted]";
}
