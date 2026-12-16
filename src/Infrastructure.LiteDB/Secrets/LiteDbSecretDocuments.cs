// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Infrastructure.LiteDb;

using System.Globalization;
using System.Text;
using BridgingIT.DevKit.Common;

/// <summary>Maps secret metadata and version envelopes to separate native collections.</summary>
/// <example><code>var name = LiteDbSecretDocuments.Name(info, secretId);</code></example>
public static class LiteDbSecretDocuments
{
    internal const string VersionProjection = "{ _id: $._id, SecretId: $.SecretId, Version: $.Version, IsSecret: $.IsSecret, IsBinary: $.IsBinary, ContentType: $.ContentType, Description: $.Description, CreatedAt: $.CreatedAt, UpdatedAt: $.UpdatedAt, ExpiresAt: $.ExpiresAt }";

    /// <summary>Builds a metadata document. An omitted ID requests a native Int64 identity on insert.</summary>
    /// <example><code>var row = LiteDbSecretDocuments.Name(info);</code></example>
    public static BsonDocument Name(SecretInfo info, long? secretId = null)
    {
        var row = Metadata(info);
        var normalized = SecretNames.Normalize(info.Name);
        row["Name"] = info.Name;
        row["NormalizedName"] = NameKey(normalized);
        row["PageKey"] = PageKey(normalized, info.DeletedAt.HasValue);
        row["Revision"] = info.Revision;
        row["Enabled"] = info.Enabled;
        row["DeletedAt"] = Ticks(info.DeletedAt);
        row["RecoverUntil"] = Ticks(info.RecoverUntil);
        if (secretId is { } id)
        {
            row["_id"] = id;
            if (info.ExpiresAt.HasValue && !info.DeletedAt.HasValue)
            {
                row["ExpiryKey"] = Deadline(info.ExpiresAt.Value, id);
            }

            if (info.RecoverUntil.HasValue && info.DeletedAt.HasValue)
            {
                row["RecoveryKey"] = Deadline(info.RecoverUntil.Value, id);
            }
        }

        return row;
    }

    /// <summary>Builds one version with an ordered composite identity and its exact storage format.</summary>
    /// <example><code>var row = LiteDbSecretDocuments.Version(secretId, stored);</code></example>
    public static BsonDocument Version(long secretId, StoredSecret version)
    {
        var row = Metadata(version.Info);
        row["_id"] = VersionKey(secretId, row["Version"].AsInt64);
        row["SecretId"] = secretId;
        SetPayload(row, version);
        return row;
    }

    internal static void SetPayload(BsonDocument row, StoredSecret stored)
    {
        row["Encrypted"] = stored.Encrypted;
        row["KeyId"] = stored.KeyId;
        row["KeyIndex"] = NameKey((stored.KeyId ?? string.Empty) + "\0" + row["_id"].AsString);
        row["Payload"] = stored.GetPayload();
    }

    internal static SecretInfo Info(BsonDocument name, BsonDocument version = null)
    {
        var row = version ?? name;
        var current = row["Version"].AsInt64 == name["Version"].AsInt64;
        return new(
            name["Name"].AsString, row["Version"].AsInt64.ToString(CultureInfo.InvariantCulture), name["Revision"].AsString,
            !row["IsSecret"].IsBoolean || row["IsSecret"].AsBoolean, row["IsBinary"].AsBoolean,
            row["ContentType"].AsString, row["Description"].AsString, name["Enabled"].AsBoolean,
            Date(row["ExpiresAt"]), Date(row["CreatedAt"]), Date(current ? name["UpdatedAt"] : row["UpdatedAt"]),
            Date(name["DeletedAt"]), Date(name["RecoverUntil"]), current);
    }

    internal static StoredSecret Stored(BsonDocument name, BsonDocument version)
    {
        var info = Info(name, version);
        if (info.IsCurrent && (name["IsSecret"] != version["IsSecret"] || name["IsBinary"] != version["IsBinary"] ||
            name["ContentType"] != version["ContentType"]))
        {
            throw new InvalidDataException("Current secret metadata does not match the retained version.");
        }

        return new(info, version["Payload"].AsBinary, version["Encrypted"].AsBoolean, version["KeyId"].AsString);
    }

    // Binary UTF-16BE follows ordinal comparison regardless of the database's string collation.
    internal static byte[] NameKey(string normalized) => Encoding.BigEndianUnicode.GetBytes(normalized);

    internal static byte[] PageKey(string normalized, bool deleted) => [deleted ? (byte)1 : (byte)0, .. NameKey(normalized)];

    internal static string VersionKey(long id, long number) => $"{id:x16}{number:x16}";

    internal static string Deadline(DateTimeOffset deadline, long id) => $"{deadline.UtcTicks:x16}{id:x16}";

    private static BsonDocument Metadata(SecretInfo info) => new()
    {
        ["Version"] = long.Parse(info.Version, NumberStyles.None, CultureInfo.InvariantCulture),
        ["IsSecret"] = info.IsSecret,
        ["IsBinary"] = info.IsBinary,
        ["ContentType"] = info.ContentType,
        ["Description"] = info.Description,
        ["CreatedAt"] = Ticks(info.CreatedAt),
        ["UpdatedAt"] = Ticks(info.UpdatedAt),
        ["ExpiresAt"] = Ticks(info.ExpiresAt)
    };

    private static BsonValue Ticks(DateTimeOffset? date) => date.HasValue ? new BsonValue(date.Value.UtcTicks) : BsonValue.Null;

    private static DateTimeOffset? Date(BsonValue value) => value.IsNull ? null : new DateTimeOffset(value.AsInt64, TimeSpan.Zero);
}
