// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace Fictional.Catalog;

using BridgingIT.DevKit.Domain.Model;

/// <summary>Identifies a catalog item independently of its current stock-keeping code.</summary>
/// <example><code>var itemId = CatalogItemId.Create("CAT-1024");</code></example>
[TypedEntityId<string>]
public partial class CatalogItemId;
