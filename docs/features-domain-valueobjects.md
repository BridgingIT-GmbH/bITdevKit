<img class="bdk-doc-icon" src="assets/features/value-objects.svg" width="32" height="32" alt="" align="right">

# Domain Value Objects

> Represent domain values with meaningful types, content equality, and factories that protect their invariants.

[TOC]

## Overview

A value object describes a value through its contents. Two ordered quantities of two units are
equal. Two purchase-order lines with the same quantity still have separate identities. Use value
objects for quantities, money, addresses, limits, and other concepts that can be replaced as a
whole. Use entities when the model must track the same thing through changes.

This guide uses the purchasing and inventory concepts from [Domain Model](features-domain.md#model-the-domain).
The building blocks are in `BridgingIT.DevKit.Domain`, under the
`BridgingIT.DevKit.Domain.Model` namespace.

## Challenges

A plain integer does not distinguish an ordered quantity from a stock count. Zero is valid for
stock, but an order line requires a positive quantity. A decimal amount also needs a currency
before it can represent a price.

Repeated checks at every caller let these rules drift. Mutable values can also change after
they enter an aggregate, a dictionary, or a set, breaking assumptions about their equality.

## Solution

Put validation and normalization in a factory that returns `Result<T>`. Keep the resulting state
immutable, and define equality using the components that give the value its business meaning.
Replace the complete value when it changes.

An aggregate owns the decisions that involve its current state. `OrderedQuantity` validates a
positive number of units. The purchase-order root decides whether its lifecycle permits changing
that quantity or posting a receipt. See [Domain Aggregates](features-domain-aggregates.md).

## Key Features

- `ValueObject` provides equality over the concrete type and its ordered components.
- Scalar base classes remove repeated equality and comparison code.
- Built-in values cover mailboxes, web links, text, percentages, currencies, exchange rates, temperatures, and locations.
- `TimeInterval` expresses UTC delivery windows with an exclusive end.
- `InclusiveRange<T>` and `NonEmptyList<T>` express bounds and collection cardinality.
- Factory contracts let DevKit JSON deserialization reuse validation and normalization.

## Architecture

The general bases leave the value's shape to the concrete class. Scalar bases define one stored
value. Factories on the concrete types supply the domain rules.

| Type | Role |
| --- | --- |
| `ValueObject` | Equality over components returned by `GetAtomicValues()` |
| `SingleValueObject<TValue>` | One immutable `Value` used as the sole equality component |
| `ComparableSingleValueObject<TValue>` | Scalar equality and ordering within a concrete type |
| `ComparableValueObject` | General base for ordering several comparable components |
| `DecimalValueObject` | Existing amount-based base with `Amount` and decimal operators |
| `EmailAddress` | Validated and normalized mailbox address |
| `NonBlankString` | Trimmed text that is neither empty nor whitespace-only |
| `WebAddress` | Canonical absolute HTTP or HTTPS link with fragment-aware equality |
| `Percentage` | Decimal percentage with explicit percent and fraction input |
| `Currency` | Supported currency code and its derived symbol |
| `Money` | Decimal amount together with a currency |
| `ExchangeRate` | Positive multiplier between a source and target currency |
| `TimeInterval` | Nonempty UTC interval with an inclusive start and exclusive end |
| `Temperature` | Celsius and Fahrenheit readings stored as a Celsius `double` |
| `GeoCoordinate` | Finite latitude and longitude in degrees |
| `CountryCode` | Assigned ISO 3166-1 alpha-2 code and its English display name |
| `InclusiveRange<T>` | Inclusive lower and upper bounds |
| `NonEmptyList<T>` | Ordered snapshot containing at least one element |
| `EnumerationValueObject` variants | Existing fixed sets of declared value objects |

Factories return new values or declared enumeration members. Value objects do not need their own
repository. Persist them as part of the aggregate that owns them. Keep references to separate
aggregates as [strongly typed IDs](features-domain-typedids.md).

## Use Cases

- Distinguish positive order quantities from nonnegative stock counts.
- Compare supplier limits and quotes using amounts in an agreed currency.
- Validate mailbox syntax while keeping directory-specific identity rules explicit.
- Require a receipt to contain entries before an aggregate processes it.
- Combine several fields into a delivery address that is validated and replaced together.

## Basic Usage

`OrderedQuantity` from the purchasing model requires a positive number of units. Its private
constructor ensures callers use the validating factory. The scalar base supplies equality,
hashing, and ordering.

<!-- value-object-source: OrderedQuantity.cs -->
```csharp
public sealed class OrderedQuantity : ComparableSingleValueObject<int>
{
    private OrderedQuantity(int value) : base(value) { }

    public static Result<OrderedQuantity> Create(int value) => value > 0
        ? Result<OrderedQuantity>.Success(new OrderedQuantity(value))
        : Result<OrderedQuantity>.Failure("Quantity must be positive.");
}
```

Check the result before passing its value to an aggregate operation.

<!-- value-object-source: QuantityUsage.cs -->
```csharp
var quantity = OrderedQuantity.Create(2);
if (quantity.IsSuccess)
{
    var same = OrderedQuantity.Create(2).Value;
    var larger = OrderedQuantity.Create(3).Value;
    var equal = quantity.Value == same; // true
    var less = quantity.Value < larger; // true
}

var invalidQuantity = OrderedQuantity.Create(0); // failure
```

Use `SingleValueObject<TValue>` when a scalar needs equality without ordering. Use
`ComparableSingleValueObject<TValue>` when the domain also needs sorting or relational comparisons.
The stock model uses a separate `StockOnHand` type because its factory permits zero.

## Equality and immutability

The default `ValueObject` equality requires the same concrete unproxied type, the same number of
components, and equal components in the same order. An `OrderedQuantity` and a `StockOnHand`
remain different values even when both hold the integer two. Null components can participate in
equality, but each concrete factory decides whether null is valid for its model.

Return every component that defines equality from `GetAtomicValues()` in a stable order.
`SingleValueObject<TValue>` already supplies its `Value` and seals that implementation. Equal
values have equal hash codes. Hash codes are implementation details for in-memory collections,
so persist the value's components rather than its hash code.

A getter-only property does not make a mutable object stored inside it immutable. Keep nested
components immutable and copy incoming collections. `NonEmptyList<T>` copies the sequence, but
the elements still need to be immutable. A collection returned as one atomic component uses that
collection type's equality. Use a value collection with content equality when the elements define
the value.

## Model a value with several components

A delivery address is equal when its normalized street and postal code are equal. Both fields
are required, and the factory trims them before constructing the value. The `JsonFactory`
attribute names the properties supplied to that factory in parameter order.

<!-- factory-source: DeliveryAddress.cs -->
```csharp
[JsonFactory(nameof(Street), nameof(PostalCode))]
public sealed class DeliveryAddress : ValueObject
{
    private DeliveryAddress(string street, string postalCode)
    {
        this.Street = street;
        this.PostalCode = postalCode;
    }

    public string Street { get; }

    public string PostalCode { get; }

    public static Result<DeliveryAddress> Create(string street, string postalCode) =>
        string.IsNullOrWhiteSpace(street) || string.IsNullOrWhiteSpace(postalCode)
            ? Result<DeliveryAddress>.Failure("Supply a street and postal code.")
            : Result<DeliveryAddress>.Success(new DeliveryAddress(street.Trim(), postalCode.Trim()));

    protected override IEnumerable<object> GetAtomicValues() => [this.Street, this.PostalCode];
}
```

Changing either field means creating a replacement address. Assign that replacement through the
aggregate's business operation so the root can enforce its own rules and record an event.

## Ordering

`ComparableSingleValueObject<TValue>` orders values of the same concrete type. Null sorts before
an instance. Comparing different concrete types throws `ArgumentException`. String scalars use
ordinal ordering, and other scalars use their default comparer. Choose a scalar whose ordering
agrees with its equality.

For values with several ordered components, `ComparableValueObject` supplies the general
comparison operators. Implement `GetComparableAtomicValues()` with compatible, non-null
components in comparison order. Comparing different concrete types throws
`InvalidOperationException`. Keep the component count and order consistent across instances.

`DecimalValueObject` remains available for existing amount-based types. It exposes `Amount`,
decimal conversion, and amount operators. For new numeric concepts, the scalar bases keep the
concrete type's equality and ordering rules together. Keep money operations typed as `Money` so
addition, subtraction, and equality use its currency-aware implementations.

## Nonblank text and web links

`NonBlankString.Create` trims surrounding whitespace and rejects null, empty, and whitespace-only
input. Casing and internal whitespace remain unchanged. Named types such as `SupplierName` can
reuse this validation and add their own length or format policies.

`WebAddress.Create` accepts absolute HTTP or HTTPS addresses without credentials or control
characters. BCL URI handling normalizes the scheme, host, default port, and dot segments.
Internationalized hosts use ASCII IDNA form, and percent-escape hex digits use uppercase.
Path and query casing, query parameter order, and fragments remain significant to equality.
`ToUri()` returns a BCL `Uri` for integration code.

<!-- value-object-source: TextAndLinkUsage.cs -->
```csharp
var productName = NonBlankString.Create("  Packing tape  ");
var catalogLink = WebAddress.Create("HTTPS://SUPPLIER.EXAMPLE:443/Orders#details");
if (productName.IsSuccess && catalogLink.IsSuccess)
{
    var label = productName.Value.Value; // Packing tape
    var uri = catalogLink.Value.ToUri(); // https://supplier.example/Orders#details
}
```

## Email addresses

`EmailAddress.Create` returns `Result<EmailAddress>`. It trims surrounding whitespace, preserves
the local part's spelling and case, and converts DNS domains to lowercase ASCII with IDNA.
It also accepts quoted local parts, internationalized local parts, and IPv4 or IPv6 address
literals. Display names, comments, address lists, control characters, and malformed domains fail
validation. The normalized address must fit within 254 UTF-8 bytes, with at most 64 bytes in the
local part. `EmailAddress.MaxLength` exposes the overall limit for persistence mappings.

<!-- value-object-source: EmailAddressUsage.cs -->
```csharp
var email = EmailAddress.Create(" Buyer@BÜCHER.EXAMPLE ");
if (email.IsSuccess)
{
    var mailbox = email.Value.Value; // Buyer@xn--bcher-kva.example
}
```

Equality compares the normalized value. Domain case and Unicode or IDNA domain spellings
therefore compare equally, while `Buyer@example.com` and `buyer@example.com` remain distinct.
This follows the [SMTP rules for local-part casing](https://www.rfc-editor.org/rfc/rfc5321.html#section-2.4).

A directory can define a more specific policy. The purchasing model's
[`SupplierEmailAddress`](features-domain.md#value-objects-and-status) lowercases its input before
calling the shared factory. Provider-specific rules for dots or tags remain domain policy.
Syntax validation does not check whether a mailbox exists or accepts messages.

## Currency and money

`Currency.Create(code)` accepts supported codes such as `EUR` and `USD` and throws
`ArgumentException` for unsupported codes. The implicit string conversion uses this same
factory, including its requirement for uppercase codes. `Code` identifies the currency, and `Symbol` derives
from that code. Convenience properties such as `Currency.Euro` provide the same values.

`Money.Create(amount, currency)` combines both equality components and requires a non-null
currency. The amount retains decimal precision and can be negative. Addition and subtraction
require equal currencies and throw `InvalidOperationException` when they differ. Currency
conversion uses an explicit `ExchangeRate`. Rate selection and business rounding rules belong
in the domain operation that needs them.

<!-- value-object-source: MoneyUsage.cs -->
```csharp
var unitPrice = Money.Create(12.50m, Currency.Euro);
var quote = unitPrice + unitPrice;
var totalEur = quote.Amount; // 25.00
var currencyCode = quote.Currency.Code; // EUR
var emptyBalance = Money.Zero(Currency.Euro);
```

The overloads `Money.Create(amount)` and `Money.Zero()` use USD. Supply the currency explicitly
when it is part of the business context.

## Percentages

`Percentage.Value` stores percent units, so 15 means fifteen percent. `FromPercent(15m)` and
`FromFraction(0.15m)` construct equal values. `Fraction` exposes 0.15 for that value. `Of`,
`Increase`, and `Decrease` operate on decimal amounts without business rounding. Arithmetic uses
the precision and overflow behavior of `decimal`; `FromFraction` reports conversion overflow
through a failed result.

Negative values and values above 100 are valid in this general type. A domain-specific discount
or completion type can impose tighter bounds. A five-percentage-point change from 20% gives
25%, while a five-percent relative increase gives 21%.

<!-- value-object-source: PercentageUsage.cs -->
```csharp
var discount = Percentage.FromPercent(15m);
if (discount.IsSuccess)
{
    var savingEur = discount.Value.Of(quote.Amount); // 3.75
    var discountedEur = discount.Value.Decrease(quote.Amount); // 21.25
}
```

## Exchange rates

`ExchangeRate.Create(fromCurrency, toCurrency, rate)` requires both currencies and a positive
multiplier. A same-currency rate must equal one. `Convert` returns a failure for the wrong source
currency, a null amount, or decimal overflow. Negative and zero money amounts remain valid.

The single-argument conversion performs no business rounding. Its overload accepts an explicit
decimal scale from zero through 28 and a `MidpointRounding` mode. `Invert()` reverses the pair
when its positive inverse can be represented as a decimal. External providers, quotation dates,
and the choice of which rate to use remain outside this fixed value.

<!-- value-object-source: ExchangeRateUsage.cs -->
```csharp
var exchange = ExchangeRate.Create(Currency.Euro, Currency.UsDollar, 1.08m);
if (exchange.IsSuccess)
{
    var converted = exchange.Value.Convert(quote, 2, MidpointRounding.ToEven); // USD 27.00
}
```

## Delivery intervals

`TimeInterval.Create(start, end)` requires the end to be strictly after the start. Endpoints are
`DateTimeOffset` values normalized to UTC. The start is included and the end is excluded, so
consecutive delivery slots can meet at an endpoint without overlapping.

`Duration` is elapsed time. `Contains`, `Overlaps`, and `IsAdjacentTo` operate on instants.
`Intersection` returns a failed result for disjoint or merely adjacent intervals. Calendar-day
and local-time scheduling policies remain separate from this interval of instants.

<!-- value-object-source: TimeIntervalUsage.cs -->
```csharp
var deliveryStart = new DateTimeOffset(2026, 12, 9, 10, 0, 0, TimeSpan.FromHours(2));
var deliveryWindow = TimeInterval.Create(deliveryStart, deliveryStart.AddHours(2));
if (deliveryWindow.IsSuccess)
{
    var includesStart = deliveryWindow.Value.Contains(deliveryStart); // true
    var includesEnd = deliveryWindow.Value.Contains(deliveryStart.AddHours(2)); // false
}
```

## Temperatures

Use `Temperature.FromCelsius` or `Temperature.FromFahrenheit` at the point where you know
the input unit. Both factories return a failed result for non-finite readings and values
below absolute zero (−273.15 °C or −459.67 °F). `Temperature.Create` takes Celsius.

For example, `Temperature.FromFahrenheit(68)` and `Temperature.FromCelsius(20)` produce
equal temperatures. `Value` and `Celsius` both return `20`, and `Fahrenheit` returns `68`.
Equality and ordering use the stored `double` without rounding. Round for display after
converting to the desired unit.

## Countries and coordinates

`CountryCode.Create` trims and uppercases input, then validates it against the bundled assigned
ISO 3166-1 alpha-2 catalog. The snapshot contains 249 codes, verified on 2026-12-09 against
[RIPE's maintained ISO list](https://www.ripe.net/community/internet-governance/internet-technical-community/the-rir-system/list-of-country-codes-and-rirs/).
Validation uses the same catalog on every platform and does not query locale databases or the
network. Updating the catalog is an explicit release change.

`GB` is recognized; reserved or unassigned alternatives such as `UK`, `EU`, and `XK`, and retired
codes such as `SU` and `AN`, are rejected. `SupportedCodes` exposes the immutable assigned-code
set. `Value` and `ToString()` return the code, and equality uses only that code.

`Name` returns the bundled English display name, such as `Germany` for `DE`. Names come from the
[iso-codes catalog](https://salsa.debian.org/iso-codes-team/iso-codes/-/blob/main/data/iso_3166-1.json),
using its common name where available. They do not change with the current culture. JSON writes
both `value` and `name`; reads derive the name from the validated code and ignore any supplied
display text. Existing code-only payloads remain valid. Localized labels, subdivisions, and
postal-address policies belong in separate components.

`GeoCoordinate.FromDegrees` and `Create` validate finite latitude between -90 and 90 and
longitude between -180 and 180, including their boundaries. Values retain their precision and
compare by their coordinate components. The value object performs no geocoding or routing.

<!-- value-object-source: LocationUsage.cs -->
```csharp
var destination = CountryCode.Create(" de ");
var warehouse = GeoCoordinate.FromDegrees(52.52, 13.405);
if (destination.IsSuccess && warehouse.IsSuccess)
{
    var country = destination.Value.Value; // DE
    var countryName = destination.Value.Name; // Germany
    var latitude = warehouse.Value.Latitude; // 52.52 degrees
}
```

## Inclusive ranges

`InclusiveRange<T>.Create(min, max)` returns a failure for null bounds or a minimum above the
maximum. Equal bounds define a valid point range. `Contains` includes both bounds, and `Overlaps`
includes a shared endpoint. `T` implements `IComparable<T>`. Strings use ordinal ordering, while
other values use their default comparer.

<!-- value-object-source: RangeUsage.cs -->
```csharp
var limits = InclusiveRange<decimal>.Create(0m, 250m);
if (limits.IsSuccess)
{
    var acceptsLimit = limits.Value.Contains(250m); // true
    var nextBand = InclusiveRange<decimal>.Create(250m, 500m).Value;
    var overlaps = limits.Value.Overlaps(nextBand); // true
}
```

Use a range of `StockOnHand` values to express a reorder band. The stock type validates each
bound, while the range validates their ordering. See
[Use a range of stock levels](features-domain.md#use-a-range-of-stock-levels).

## Nonempty lists

`NonEmptyList<T>.Create(items)` returns a failure for a null or empty sequence. It copies the
input once and exposes `IReadOnlyList<T>`, indexing, and enumeration. Equality and hashing use
the elements in order, including repeated elements and null positions.

<!-- value-object-source: ListUsage.cs -->
```csharp
var source = new[] { 2, 1, 2 };
var receiptUnits = NonEmptyList<int>.Create(source);
source[0] = 99;
if (receiptUnits.IsSuccess)
{
    var first = receiptUnits.Value[0]; // 2, from the snapshot
    var count = receiptUnits.Value.Count; // 3
}
```

Nonempty does not imply positive units, unique line IDs, or non-null elements. The purchase-order
root checks those rules when it receives a `NonEmptyList<ReceiptLine>`. Validate the complete
receipt before mutating any line so a failed entry leaves the aggregate intact.

## Existing enumeration value objects

The existing `EnumerationValueObject<TEnumeration>` and
`EnumerationValueObject<TEnumeration, TKey>` bases support declared members with a string key
or a struct key and name. Their lookup methods return null for an unknown non-null key.
Use the [smart enumeration bases](common-smart-enumerations.md) for new fixed sets that need
stable IDs and richer metadata.

<!-- value-object-source: ReceivingMethod.cs -->
```csharp
public sealed class ReceivingMethod : EnumerationValueObject<ReceivingMethod>
{
    public static readonly ReceivingMethod Courier = new("Courier");

    public static readonly ReceivingMethod Collection = new("Collection");

    private ReceivingMethod(string key) : base(key) { }
}
```

`ReceivingMethod.FromKey("Courier")` returns the declared Courier instance. For a struct key,
use `EnumerationValueObject<TEnumeration, TKey>.Create(key)` or `Create(name)`. DevKit JSON
reads resolve these declared members and reject unknown keys. Names and other declaration
metadata come from the resolved instance.

## Persistence and JSON

Map value objects inside the owning aggregate. Store scalar values through explicit conversions,
and reconstruct them through their factories when loading. Convert a failed factory result into
a materialization error so invalid stored values do not become silently missing values.
Map multi-component values together when their invariant spans several fields. Keep provider
configuration in Infrastructure.

`DefaultJsonSerializerOptions.Create()` and the default `SystemTextJsonSerializer` use the
factory contracts declared by the built-in types. Single-value subclasses need a public static
`Create(TValue)` that returns the concrete type or `Result<TConcrete>`. For custom general
value objects, declare `JsonFactory` as shown on `DeliveryAddress`.

Factory validation and normalization run on every non-null JSON read. A failed factory becomes
a `JsonException`. JSON null represents an absent reference. Object writes retain computed
metadata such as a currency symbol, while reads leave that metadata under factory control.
Plain `JsonSerializerOptions` need an explicitly registered `FactoryJsonConverterFactory`.
String-backed factory values, including `CountryCode`, `Currency`, `EmailAddress`, `WebAddress`,
and `NonBlankString`, also work as dictionary keys. JSON uses their canonical scalar as the
property name and validates it through the factory on reads.
See [Common Serialization](common-serialization.md#factory-backed-value-objects) for wire shapes,
settings, custom factories, and result-payload serialization.

## Verify the value contract

Test the rules callers observe:

- Factories normalize valid input and reject invalid input through their documented result or exception contract.
- Equal values compare equally through typed and object references and have equal hash codes.
- Changing a significant component changes equality, and different concrete types remain distinct.
- Ordered values compare consistently with equality and handle their boundary values.
- Collection snapshots retain their contents when the caller later changes the input sequence.
- JSON round-trips preserve nested values and reject inputs that violate the factories.

The [purchasing model](features-domain.md#model-the-domain) shows how these values participate in
aggregate operations, supplier policies, requester handlers, and repository persistence.
