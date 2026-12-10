// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.Model;

/// <summary>Represents a fixed positive decimal multiplier between two currencies.</summary>
/// <remarks>Rate lookup, quotation dates, and provider selection remain outside the value object.</remarks>
/// <example><code>var converted = ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.08m).Value.Convert(Money.Create(100m, Currency.Euro));</code></example>
[JsonFactory(nameof(FromCurrency), nameof(ToCurrency), nameof(Rate))]
public sealed class ExchangeRate : ValueObject
{
    private ExchangeRate(Currency fromCurrency, Currency toCurrency, decimal rate) =>
        (this.FromCurrency, this.ToCurrency, this.Rate) = (fromCurrency, toCurrency, rate);

    /// <summary>Gets the required currency of the amount to convert.</summary>
    /// <example><code>var source = rate.FromCurrency;</code></example>
    public Currency FromCurrency { get; }

    /// <summary>Gets the currency of the converted amount.</summary>
    /// <example><code>var target = rate.ToCurrency;</code></example>
    public Currency ToCurrency { get; }

    /// <summary>Gets the positive multiplier applied to a source amount.</summary>
    /// <example><code>var multiplier = rate.Rate;</code></example>
    public decimal Rate { get; }

    /// <summary>Creates a rate with both currencies and a positive multiplier. Same-currency rates must equal one.</summary>
    /// <example><code>var rate = ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.08m);</code></example>
    public static Result<ExchangeRate> Create(Currency fromCurrency, Currency toCurrency, decimal rate) =>
        fromCurrency is null || toCurrency is null || rate <= 0m || (fromCurrency == toCurrency && rate != 1m)
            ? Result<ExchangeRate>.Failure("Supply both currencies and a positive rate; same-currency rates must equal one.")
            : Result<ExchangeRate>.Success(new ExchangeRate(fromCurrency, toCurrency, rate));

    /// <summary>Converts a matching source amount without business rounding, or fails on a mismatch or overflow.</summary>
    /// <example><code>var converted = rate.Convert(Money.Create(100m, Currency.Euro));</code></example>
    public Result<Money> Convert(Money amount) => this.ConvertCore(amount, null, MidpointRounding.ToEven);

    /// <summary>Converts a matching source amount with an explicitly chosen decimal scale and rounding mode.</summary>
    /// <example><code>var converted = rate.Convert(amount, 2, MidpointRounding.ToEven);</code></example>
    public Result<Money> Convert(Money amount, int decimalPlaces, MidpointRounding rounding) =>
        decimalPlaces is < 0 or > 28 || !Enum.IsDefined(rounding)
            ? Result<Money>.Failure("Supply a decimal scale from zero through 28 and a defined rounding mode.")
            : this.ConvertCore(amount, decimalPlaces, rounding);

    /// <summary>Returns the inverse pair, or fails when its positive multiplier cannot be represented as a decimal.</summary>
    /// <example><code>var inverse = rate.Invert();</code></example>
    public Result<ExchangeRate> Invert() => Create(this.ToCurrency, this.FromCurrency, 1m / this.Rate);

    /// <summary>Combines the ordered currency pair and its multiplier into a hash code.</summary>
    /// <example><code>var unique = rates.ToHashSet();</code></example>
    public override int GetHashCode() => HashCode.Combine(this.FromCurrency, this.ToCurrency, this.Rate);

    /// <inheritdoc/>
    protected override IEnumerable<object> GetAtomicValues() => [this.FromCurrency, this.ToCurrency, this.Rate];

    private Result<Money> ConvertCore(Money amount, int? decimalPlaces, MidpointRounding rounding)
    {
        if (amount is null || amount.Currency != this.FromCurrency)
        {
            return Result<Money>.Failure("The amount must use the exchange rate's source currency.");
        }

        try
        {
            var converted = amount.Amount * this.Rate;
            if (decimalPlaces.HasValue)
            {
                converted = decimal.Round(converted, decimalPlaces.Value, rounding);
            }

            return Result<Money>.Success(Money.Create(converted, this.ToCurrency));
        }
        catch (OverflowException)
        {
            return Result<Money>.Failure("The converted amount exceeds decimal capacity.");
        }
    }
}
