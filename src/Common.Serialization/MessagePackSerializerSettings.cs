// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Common;

using MessagePack;

/// <summary>
///     Provides the standard MessagePack options used by DevKit serializers.
/// </summary>
/// <example>
///     <code>var options = MessagePackSerializerSettings.Create();</code>
/// </example>
public static class MessagePackSerializerSettings
{
    private static readonly MessagePackSerializerOptions Options = new(new MessagePackFormatterResolver(
        MessagePackFormatterFactory.Default.WithContractless(allowPrivate: true))
    {
        // Existing payloads may contain nulls or omit members that are now marked required.
        ValidateNullableAnnotations = false,
        ValidateRequiredMembers = false
    });

    /// <summary>
    ///     Gets contractless resolver options that allow serialization of private members.
    /// </summary>
    /// <returns>The shared MessagePack serializer options.</returns>
    /// <example>
    ///     <code>var bytes = MessagePack.MessagePackSerializer.Serialize("sample", MessagePackSerializerSettings.Create());</code>
    /// </example>
    public static MessagePackSerializerOptions Create()
    {
        return Options;
    }
}
