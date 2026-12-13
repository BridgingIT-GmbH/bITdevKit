---
created: 2026-12-08
status: implemented
---

# Domain Modeling Hardening

## Problem statement

Smart enumerations work for the common cases covered by the current suite, but member discovery can throw on unrelated fields, ordering can collapse unequal members in sorted collections, and equality can change when a caller upcasts. The source generator can break valid consumer builds. Some enumeration JSON converters silently drop null collection elements. `ValueObject` also has inconsistent equality across overloads and mismatched component lengths.

The Domain Model guide introduces these building blocks but gives readers little help composing them into a complete model. Value objects, aggregate invariants, factories, domain services, and repositories need executable examples tied to the same domain.

## Solution

Harden the existing smart-enumeration and value-object APIs, verify compatibility through their callers and adapters, and measure performance against a pinned revision. Rewrite the Domain Model guide around a fictional purchase-order model that demonstrates the contracts in this specification. Compile and exercise the reference model in tests without a terminal host. The [terminal application specification](spec-orderfiesta-terminal.md) follows this work and applies the same model in an interactive backoffice.

## Smart enumeration contracts

### Compatibility and discovery

- Preserve `Enumeration`, `Enumeration<TValue>`, `Enumeration<TId, TValue>`, the `IEnumeration` interfaces, existing public and protected signatures, and existing generated members. Keep writable member fields, stored ID values and EF provider types, and existing object and scalar JSON formats. Document deliberate corrections.
- Discover enumeration instances from public static fields declared on the requested type, in existing discovery order. Skip unrelated field values and null slots. Retain each same-instance alias in `GetAll<TEnumeration>()`. Lookups return the declared instance, including when several fields alias it.
- Validate the full declaration before returning a lookup result, even if a matching member precedes a conflicting pair. `GetAll<TEnumeration>().ToArray()` also validates the full declaration. Distinct instances sharing an equal ID raise the same `InvalidOperationException` in both paths. The message includes the type, ID, and both field names. Document the materialized `GetAll` call for early validation.
- Reuse discovery metadata per concrete enumeration type. Keep later replacements of writable fields and changes to supported member properties observable. Concurrent first use and static initialization must never publish an incomplete catalog.

### Lookup, equality, and ordering

- Add `TryFromId<TEnumeration>` and `TryFromValue<TEnumeration>` to all three runtime variants using their existing generic constraints. On a miss, the Try methods return `false` and the default output. `FromId` and `FromValue` keep throwing `InvalidOperationException` on a miss. Invalid declarations raise their diagnostic through either method family.
- ID equality for strings is ordinal. Preserve ordinal-ignore-case string value matching on `Enumeration` and generic value equality on the generic bases. Multiple members with equal values retain first-match behavior. Generated conversion from string keeps ordinal matching and returns `null` on a miss.
- Default equality and hashing use the concrete runtime type and ID. `==`, `!=`, typed `Equals`, `object.Equals`, and interface equality agree across upcasts. Preserve the existing typed virtual override hooks. Use null-safe ID and value comparisons. In-memory lookup can resolve a declared reference member with a null ID. `ToString()` returns an empty string for a null value.
- `CompareTo(null)` returns `1`. Comparing different concrete types throws `ArgumentException`. Compare string IDs ordinally within a type. Custom ID types must provide consistent equality, hashing, and ordering.

### Source generation

- Keep generation scoped to eligible partial classes that directly derive from the non-generic `Enumeration`. Preserve the generated private constructors, `GetAll()`, `GetById(int)`, and implicit conversions. The new Try methods live on the runtime bases.
- Emit one source per type symbol with a namespace-qualified identity for the source hint. Support the global namespace. Match declaration accessibility, and derive constructor parameters in declared order from assignable instance auto-properties. Exclude computed properties, indexers, static properties, and redeclarations of `Id` and `Value`. Preserve optional defaults and render nullable and generic property types correctly. Reuse an existing compatible handwritten constructor or member.
- Use `TryFromId` for generated `GetById(int)` and the integer conversion. Keep the existing string conversion behavior on the validated catalog. Report unsupported nested or generic generation targets through a source-located diagnostic.

### Persistence, serialization, and filters

- Keep the ID-only JSON converters' supported scalar encodings and unknown-ID failure contract. A scalar `null` represents an absent member. Writing a non-null member with a null ID throws `JsonException`. Preserve null positions in reference-type lists and collections and a single null entry in sets. Keep null and empty containers distinct.
- Preserve the default JSON resolver's object form, including its creation of a detached instance for an unknown object ID. The opt-in scalar converter returns the declared instance for a known ID.
- Allow JSON and EF ID converters to accept non-comparable `TValue` payloads. Keep EF ID storage and hydration through the existing converter arities. Preserve DataPorter import and export settings, including configured casing, and filtering by typed members or scalar IDs.

## Value objects and aggregate invariants

- `ValueObject.Equals(ValueObject)` and `Equals(object)` share the same unproxied-type and component checks. Equal values require equal numbers of atomic components in the same order. Check type and component count identically in both comparison directions. Preserve equality for null components and existing hashes for nonempty sequences. The empty sequence hashes to `0`. Keep existing Money, Currency, and comparable value-object behavior.
- Compare the existing `ValueObject` pattern and explicit EF mappings with an opt-in single-value base using validated `Quantity` and fictional `SupplierEmailAddress` fixtures. Preserve normalization, factories, concrete-type equality, and validation on rehydration. Retain a shared base only if it removes repeated value storage and equality code in both cases without adding adapter work. Retain a shared EF converter only if it simplifies both mappings and delegates reconstruction to the type's validating factory. Record the evidence and the decision.
- Demonstrate all-or-nothing line replacement by preparing and validating a complete proposed collection before installing it and recording an event. Reject invalid quantities or duplicate line IDs without changing the existing line objects, their order, quantities, or recorded events. Describe the existing `Change()` API's ordered behavior, including the persistence of earlier mutations after a later failure. Extract a reusable replacement helper only if a second aggregate demonstrates the same preparation and application logic.

## Domain Model guide

Use the same fictional purchase-order model throughout. Show the building blocks through model and repository examples that use real DevKit APIs. Compile the model examples and exercise their behavior in tests. Use the baseline fixture to verify draft creation, persistence, status queries, and rejection of an unknown filter before changing the enumeration APIs.

1. **Identity and creation.** `PurchaseOrder` is the aggregate root and `PurchaseOrderLine` is a child entity. Use generated GUID-backed typed IDs and a factory that returns a valid draft from an assigned ID and a `SupplierId` reference. Show how a factory protects creation invariants and when to move assembly into a separate factory class.
2. **Value objects and state.** `OrderedQuantity` uses `ComparableSingleValueObject<int>` to order positive quantities. `StockOnHand` uses the same base and accepts zero. Use `NonEmptyList<ReceiptLine>` for a receipt and `InclusiveRange<T>` for supplier order limits and inventory reorder bands. Explain `GetAtomicValues()` and show how `Money` and `Currency` fit. Use `PurchaseOrderStatus` with IDs `1` through `7` for Draft, Submitted, Approved, Rejected, Partially received, Received, and Cancelled respectively.
3. **Rules, policy, and pricing.** The root enforces empty-order and draft-state rules. The application supplies supplier terms and applies a supplier eligibility policy. `PurchaseOrderPricing.Quote` uses line quantities and prices to compute `Result<Money>` without I/O. Show two units at `12.50 EUR` quoted as `25.00 EUR`. Explain the boundary between the plain C# domain service and repository orchestration.
4. **Lifecycle and events.** Show atomic `ReplaceLines`, submission, approval, rejection with a reason, revision, receipt posting, and cancellation before receipt. A failed operation preserves state and events. Receive an approved two-unit order in two receipts to illustrate the balance invariant and meaningful domain events.
5. **Repositories and specifications.** Show how `IGenericRepository<PurchaseOrder>` inserts, updates, reloads, and queries with a specification. Verify the model with an in-memory repository and with SQLite through a fresh EF Core context. Explain scalar converters, aggregate ownership, and publication of recorded events.

Keep the existing Domain Model headings and appendix anchors for smart enumerations, typed IDs, and fluent changes. Document the three enumeration bases, lookup behavior, declaration rules, and registration-free early validation in the Smart Enumerations reference. Update Common Serialization with registration, scalar and object forms, unknown IDs, and null behavior. Replace the enum-style constant switch example in the DDD Introduction with a property pattern or guard. Cross-link the relevant guides and correct misleading XML documentation on all three enumeration bases.

## Benchmark qualification

Use the existing Common Benchmarks runner and the same benchmark sources for the baseline `44270191cd762432a3d0edf0bc74a108f8443f03` and candidate. Use the same host, pinned SDK, and centrally managed BenchmarkDotNet version.

- Cover all three base classes with 4 and 128 declared readonly members. Measure complete warm `GetAll` traversal, first and last warm `FromId` and `FromValue` hits, cold first ID lookup, and an ID-only JSON round trip. Assert returned results and the declared member identity so each sample measures the intended operation.
- Run a Dry smoke test, then two paired Release comparisons. Reverse baseline and candidate order for the second pair. Use at least five measured warm iterations and ten isolated cold launches per case. Cold launches use one invocation and zero warm-up iterations. Match cases by operation, base, size, and hit position. Record iteration medians and allocated bytes per operation.
- For each base, require at least one 128-member warm lookup to improve by 10% or more in both pairs. Investigate and rerun a small warm or JSON case that slows by more than 10% in both pairs or allocates more bytes reproducibly. Report first-use cost separately. Record the revisions, runtime, runner version, host, parameters, and raw artifact locations alongside the benchmark results.

## Acceptance checks

- **Enumeration contracts.** Test the three variants, including integer, string, and GUID IDs. Cover unrelated and null fields, aliases, writable members, concurrent first use, duplicates before and after the requested member, misses, casing, null IDs and values, type-safe equality, custom override dispatch, and mixed-type and ordinal ordering. Confirm existing tests still pass.
- **Generated consumers.** Compile same-named declarations in separate namespaces, a global type, multiple partial declarations, computed and nullable properties, and declarations with compatible handwritten members. Check unsupported-target diagnostics and exercise generated lookups and conversions. Build existing solution consumers.
- **Adapters.** Verify scalar and object JSON compatibility, null positions in all collection shapes, non-comparable value payloads, and unsupported or unknown IDs. For EF, read scalar rows that predate the change, then write and reload canonically through each converter arity in SQLite. Run the existing DataPorter and smart-enum filter tests.
- **Value and model semantics.** Test cross-type equality, unequal component lengths in both directions, empty components, and equal hashes. Verify scalar ordering within a type, list snapshots and sequence equality, range endpoints and overlap, and each quantity's zero rule. Verify the purchase-order factory, normalized sample values and scalar rehydration, failed replacements and receipts with unchanged state, pricing calculation, failed submission, receiving balances, and repository reload. Record the single-value API decision using the comparison evidence.
- **Documentation and performance.** Compile the documented model and serialization examples, validate links, build the solution, and publish paired benchmark results and reproduction commands. Keep public documentation examples self-contained and use the repository's XML documentation standards for changed APIs.

## Scalar value-object evaluation

The initial evaluation used `Quantity` and `SupplierEmailAddress` with `SingleValueObject<TValue>`. With direct
`ValueObject` inheritance, each type must declare its own get-only scalar property, assign it
in the constructor, and yield it from `GetAtomicValues()`. Both tested types use those same
three steps. Both direct-inheritance variants passed the scalar validation and equality checks in a
temporary console project. The shared base supplies the storage and equality code. The factories
still validate positive quantities and enforce the sample supplier address normalization policy.
The model now uses `OrderedQuantity` with `ComparableSingleValueObject<TValue>`, which
inherits its storage and equality from the single-value base. Tests exercise concrete-type
equality, equal hashes, and the same factory rules when loading SQLite rows.

Both EF mappings keep the existing shape
`HasConversion(value => value.Value, value => ReadValue(value))`. The two reconstruction
methods call their respective factories and surface invalid rows as materialization errors.
A shared EF converter would still need both reconstruction delegates, so the example keeps
the explicit mappings. The example uses its own prepare-then-apply line replacement operation
because there is one aggregate using that operation.

Run the reference checks with these commands.

```bash
dotnet test tests/Domain.UnitTests --filter 'FullyQualifiedName~PurchaseOrderReferenceTests|FullyQualifiedName~ValueObjectContractTests|FullyQualifiedName~ValueObjectBuildingBlockTests'
dotnet test tests/Infrastructure.UnitTests --filter FullyQualifiedName~PurchaseOrderPersistenceTests
python3 tests/Domain.UnitTests/Domain/Model/Purchasing/verify-guide.py
```

## Related specifications

- [OrderFiesta Purchasing Backoffice](spec-orderfiesta-terminal.md)
- [Domain Model guide](../features-domain.md)
- [Domain Aggregates](../features-domain-aggregates.md)
- [Smart Enumerations](../common-smart-enumerations.md) and [Common Serialization](../common-serialization.md#smart-enumerations)
- [Domain Repositories](../features-domain-repositories.md) and [Domain Events](../features-domain-events.md)
- [Clean Architecture](../adr/0001-clean-onion-architecture.md) and [Modular Monolith Architecture](../adr/0003-modular-monolith-architecture.md)
- [Benchmark runner](../../benchmarks/Common.Benchmarks/README.md) and [paired results](../../benchmarks/Common.Benchmarks/Enumerations/results.md)
