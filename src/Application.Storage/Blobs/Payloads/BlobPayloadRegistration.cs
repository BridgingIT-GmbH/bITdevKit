// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Application.Storage;

using BridgingIT.DevKit.Common;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

/// <summary>Identifies a host-approved pairing of a blob payload alias and its value contract.</summary>
/// <example><code>services.AddBlobStorage(options => options.WithPayloadType&lt;MeasurementBatch, MeasurementCsvRepresentation&gt;("measurements"));</code></example>
public abstract class BlobPayloadRegistration
{
    private protected BlobPayloadRegistration(string alias)
    {
        this.Alias = alias;
    }

    /// <summary>Gets the canonical alias stored with encoded blobs.</summary>
    /// <example><code>var alias = registration.Alias;</code></example>
    public string Alias { get; }

    internal static bool IsValidAlias(string alias) =>
        alias is { Length: > 0 and <= 64 } && char.IsAsciiLetter(alias[0]) &&
        alias.All(character => char.IsAsciiLetterOrDigit(character) || character == '-');

    internal abstract bool MatchesValueType<TValue>();

    internal abstract void RegisterAdapter(IServiceCollection services);

    internal abstract string GetMediaType(IServiceProvider services);
    internal abstract Task<Result<ValueCodecFormat>> EncodeAsync(
        IServiceProvider services, Stream source, string charset, Stream destination, long maximum, CancellationToken cancellationToken);
    internal abstract Task<Result> DecodeAsync(
        IServiceProvider services, ValueCodecFormat format, Stream source, Stream destination, long maximum, CancellationToken cancellationToken);

    internal static BlobPayloadRegistration Create<T, TRepresentation>(string alias)
        where TRepresentation : class, IBlobPayloadRepresentation<T> => new Registration<T, TRepresentation>(alias);

    internal static async Task<Result<ValueCodecFormat>> EncodeValueAsync<T>(
        IServiceProvider services, Func<ValueTask<Result<T>>> getValue, Stream destination, long maximum, CancellationToken cancellationToken)
    {
        var codec = services.GetRequiredService<IValueCodec<T>>();
        var format = new ValueCodecFormat(codec.FormatId, codec.FormatVersion);
        if (!services.GetRequiredService<ValueCodecRegistry>().TryGet<T>(format, out _))
            return Result<ValueCodecFormat>.Failure(new BlobStoreSerializationError("Blob payload writer has no registered reader."));

        var value = await getValue().ConfigureAwait(false);
        if (value.IsFailure)
            return Result<ValueCodecFormat>.Failure(value);

        using var output = new LimitedWriteStream(destination, maximum, allowSeeking: !codec.Capabilities.CanWriteForwardOnly);
        var result = await codec.EncodeAsync(value.Value, output, cancellationToken).ConfigureAwait(false);
        if (output.LimitExceeded)
            return Result<ValueCodecFormat>.Failure(new BlobStoreSizeLimitExceededError(maximum == long.MaxValue ? maximum : maximum + 1, maximum));

        return result.IsSuccess && output.CompletedSuccessfully
            ? Result<ValueCodecFormat>.Success(format)
            : Result<ValueCodecFormat>.Failure(new BlobStoreSerializationError("Blob payload encoding failed."));
    }

    private sealed class Registration<T, TRepresentation>(string alias) : BlobPayloadRegistration(alias)
        where TRepresentation : class, IBlobPayloadRepresentation<T>
    {
        internal override bool MatchesValueType<TValue>() => typeof(TValue) == typeof(T);

        internal override void RegisterAdapter(IServiceCollection services) => services.TryAddScoped<TRepresentation>();

        internal override string GetMediaType(IServiceProvider services) =>
            services.GetRequiredService<TRepresentation>().MediaType;

        internal override Task<Result<ValueCodecFormat>> EncodeAsync(
            IServiceProvider services, Stream source, string charset, Stream destination, long maximum, CancellationToken cancellationToken) =>
            EncodeValueAsync<T>(services, async () =>
            {
                var representation = services.GetRequiredService<TRepresentation>();
                var value = await representation.ReadAsync(source, charset, cancellationToken).ConfigureAwait(false);
                return value.IsSuccess
                    ? value
                    : Result<T>.Failure(new BlobStoreValidationError("The request body is invalid for this payload type."));
            }, destination, maximum, cancellationToken);

        internal override async Task<Result> DecodeAsync(
            IServiceProvider services, ValueCodecFormat format, Stream source, Stream destination, long maximum, CancellationToken cancellationToken)
        {
            if (!services.GetRequiredService<ValueCodecRegistry>().TryGet<T>(format, out var codec))
                return Result.Failure(new BlobStoreSerializationError("Blob payload reader is unavailable."));

            var value = await codec.DecodeAsync(source, cancellationToken).ConfigureAwait(false);
            if (value.IsFailure)
                return value;

            using var output = new LimitedWriteStream(destination, maximum);
            var result = await services.GetRequiredService<TRepresentation>().WriteAsync(value.Value, output, cancellationToken).ConfigureAwait(false);
            return result.IsSuccess && output.CompletedSuccessfully
                ? Result.Success()
                : Result.Failure(new BlobStoreSerializationError("Blob payload representation could not be written."));
        }
    }
}
