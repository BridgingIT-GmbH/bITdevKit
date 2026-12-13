"""Compile the purchasing model and exercise the enumeration and typed ID guide snippets."""

from pathlib import Path
import re
import subprocess
from tempfile import TemporaryDirectory
from textwrap import dedent
from xml.sax.saxutils import quoteattr


ROOT = Path(__file__).resolve().parents[5]
FIXTURES = Path(__file__).resolve().parent


def read_snippets(document, marker):
    text = (ROOT / "docs" / document).read_text(encoding="utf-8")
    pattern = rf"<!-- {marker}: ([\w.]+) -->\s*\x60{{3}}csharp\n(.*?)^\s*\x60{{3}}"
    return {name: dedent(code).strip() for name, code in re.findall(pattern, text, re.MULTILINE | re.DOTALL)}


def verify_project(directory, name, snippets, references, *, imports, analyzer=None, expected=None):
    project_dir = directory / name
    project_dir.mkdir()
    project = project_dir / f"{name}.csproj"
    includes = [f"<ProjectReference Include={quoteattr(str(reference))} />" for reference in references]
    includes.extend(f"<Using Include={quoteattr(namespace)} />" for namespace in imports)
    if analyzer:
        includes.append(f"<ProjectReference Include={quoteattr(str(analyzer))} OutputItemType=\"Analyzer\" />")
    output_type = "Library" if expected is None else "Exe"
    project.write_text(
        '<Project Sdk="Microsoft.NET.Sdk">\n'
        '  <PropertyGroup>\n'
        f'    <OutputType>{output_type}</OutputType>\n'
        '    <TargetFramework>net10.0</TargetFramework>\n'
        '    <ImplicitUsings>enable</ImplicitUsings>\n'
        '    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>\n'
        '  </PropertyGroup>\n'
        '  <ItemGroup>\n    ' + '\n    '.join(includes) + '\n  </ItemGroup>\n'
        '</Project>\n',
        encoding="utf-8",
    )
    for file, code in snippets.items():
        (project_dir / file).write_text(code + "\n", encoding="utf-8")
    build = subprocess.run(["dotnet", "build", str(project), "--nologo"], cwd=ROOT,
                           stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
    if build.returncode != 0:
        raise RuntimeError(build.stdout)
    if expected is None:
        print(f"{name} compiled.")
    else:
        result = subprocess.run(
            ["dotnet", "run", "--project", str(project), "--no-build"],
            cwd=ROOT, check=True, stdout=subprocess.PIPE, text=True,
        )
        if result.stdout.splitlines() != expected:
            raise AssertionError(f"{name} produced {result.stdout!r}. Expected {expected!r}.")
        print(f"{name} passed.")
    return project


def main():
    domain = read_snippets("features-domain.md", "purchasing-source")
    domain.update(read_snippets("features-domain-aggregates.md", "purchasing-source"))
    typed_ids = read_snippets("features-domain-typedids.md", "typed-id-source")
    domain["CatalogItemId.cs"] = typed_ids.pop("CatalogItemId.cs")
    fixtures = [FIXTURES.parent / name for name in
                ("Catalog/CatalogItem.cs", "Catalog/CatalogItemId.cs", "Catalog/Sku.cs", "Inventory/Stock.cs", "Inventory/StockOnHand.cs",
                 "Purchasing/PurchaseOrder.cs", "Purchasing/PurchaseOrderFindQuery.cs", "Purchasing/PurchaseOrderSubmitCommand.cs",
                 "Purchasing/PurchaseOrderTypes.cs", "Purchasing/PurchasingServices.cs", "Purchasing/Supplier.cs",
                 "Purchasing/PurchaseOrderArrangements.cs", "Purchasing/PurchaseOrderReceiptPostedHandler.cs")]
    for path in fixtures:
        fixture = path.read_text(encoding="utf-8")
        fixture_code = "\n".join(line for line in fixture.splitlines() if not line.lstrip().startswith("//")).strip()
        namespace, fixture_code = fixture_code.split("\n\n", 1)
        fixture_code = re.sub(r"\A(?:using [\w.]+;\n)+\n?", "", fixture_code)
        if domain[path.name] != fixture_code:
            raise AssertionError(f"The documented {path.name} has diverged from its tested fixture.")
        domain[path.name] = f"{namespace}\n\n{domain[path.name]}"

    with TemporaryDirectory(prefix="bdk-domain-guide-") as directory:
        directory = Path(directory)
        model_project = verify_project(
            directory, "PurchasingModel", domain, [ROOT / "src/Domain/Domain.csproj"],
            imports=["BridgingIT.DevKit.Common", "BridgingIT.DevKit.Domain", "BridgingIT.DevKit.Domain.Model",
                     "BridgingIT.DevKit.Domain.Repositories", "Fictional.Catalog", "Microsoft.Extensions.Logging"],
            analyzer=ROOT / "src/Domain.CodeGen/Domain.CodeGen.csproj",
        )
        modeling = read_snippets("features-domain.md", "purchasing-usage")
        modeling["ModelWalkthrough.cs"] = modeling.pop("CatalogSkuUsage.cs") + "\n" + modeling["ModelWalkthrough.cs"]
        modeling["ModelWalkthrough.cs"] += "\n" + modeling.pop("ReceiptWalkthrough.cs")
        modeling["ModelWalkthrough.cs"] += """
if (order.Delivery is null || order.Offer is null || order.Delivery.Country.Name != "Germany" ||
    order.Delivery.Window.Duration != TimeSpan.FromHours(2) || order.Offer.Discount.Value != 10m ||
    order.Offer.Freight.Amount != 2.50m || PurchaseOrderPricing.Quote(order).Value.Amount != 25m ||
    PurchaseOrderPricing.QuoteInvoice(order).Value.Amount != 27m ||
    PurchaseOrderPricing.QuoteInvoice(order).Value.Currency != Currency.UsDollar ||
    order.Status != PurchaseOrderStatus.Received || order.Lines[0].RemainingUnits != 0 ||
    supplier.ContactEmail.Value != "buyer@supplier.example" || supplier.Name.Value != "Harbor Supplies" ||
    catalogItem.Id != originalId || catalogItem.Sku.Value != "TAPE-CLEAR-50")
{
    throw new InvalidOperationException("The composed purchase-order values did not retain the documented behavior.");
}
"""
        verify_project(
            directory, "DomainModeling", modeling, [model_project],
            imports=["BridgingIT.DevKit.Common", "BridgingIT.DevKit.Domain", "BridgingIT.DevKit.Domain.Model", "Fictional.Catalog", "Fictional.Purchasing"],
            expected=[],
        )
        persistence = read_snippets("features-domain.md", "persistence-source")
        persistence_root = ROOT / "tests/Infrastructure.IntegrationTests/EntityFramework/DomainModel"
        for name, code in persistence.items():
            source = (persistence_root / name).read_text()
            source = "\n".join(line for line in source.splitlines() if not line.lstrip().startswith("//")).strip()
            namespace, source = source.split("\n\n", 1)
            source = re.sub(r"\A(?:using [\w.]+;\n)+\n?", "", source).strip()
            if code != source:
                raise AssertionError(f"The documented {name} has diverged from its EF configuration.")
            persistence[name] = namespace + "\n\n" + code
        verify_project(
            directory, "PersistenceMappings", persistence,
            [model_project, ROOT / "src/Infrastructure.EntityFramework.SqlServer/Infrastructure.EntityFramework.SqlServer.csproj"],
            imports=["BridgingIT.DevKit.Common", "BridgingIT.DevKit.Domain.Model", "BridgingIT.DevKit.Infrastructure.EntityFramework",
                     "Fictional.Catalog", "Fictional.Inventory", "Fictional.Purchasing", "Microsoft.EntityFrameworkCore",
                     "Microsoft.EntityFrameworkCore.Metadata.Builders", "System.Text.Json"],
        )
        typed_ids["TypedIdUsage.cs"] += """
var restored = JsonSerializer.Deserialize<PurchaseOrderId>(JsonSerializer.Serialize(orderId));
if (draft.IsFailure || draft.Value.Id != orderId || draft.Value.SupplierId != supplierId ||
    orderId.IsEmpty || storedLineId != lineId.Value || catalogItemId.Value != "CAT-1024" || catalogItem.Sku.Value != "SKU-1024" || restored != orderId ||
    draft.Value.ReplaceLines([line]).IsFailure || draft.Value.Lines[0].CatalogItemId != catalogItemId ||
    stock.IsFailure || stock.Value.Id != stockId || stock.Value.CatalogItemId != draft.Value.Lines[0].CatalogItemId)
{
    throw new InvalidOperationException("The typed IDs did not retain their values.");
}
"""
        verify_project(
            directory, "TypedIds", typed_ids, [model_project],
            imports=["BridgingIT.DevKit.Domain.Model", "Fictional.Catalog", "Fictional.Inventory",
                     "Fictional.Purchasing", "System.Text.Json"],
            analyzer=ROOT / "src/Domain.CodeGen/Domain.CodeGen.csproj",
            expected=[],
        )
        enumerations = read_snippets("common-smart-enumerations.md", "enumeration-source")
        enumerations["EnumerationLookups.cs"] += "\n" + enumerations.pop("DeliveryMethodUsage.cs")
        enumerations["EnumerationLookups.cs"] += """
if (!ReferenceEquals(delivery, DeliveryMethod.Express) || shippingFee != 16m || standardFee != 6m ||
    expectedArrival != new DateOnly(2026, 12, 10) ||
    DeliveryMethod.Standard.EstimateArrival(dispatchedOn) != new DateOnly(2026, 12, 12))
{
    throw new InvalidOperationException("The delivery metadata did not drive the documented behavior.");
}
foreach (var invalidWeight in new[] { 0m, -1m })
{
    try
    {
        delivery.Quote(invalidWeight);
        throw new InvalidOperationException("The delivery quote accepted a nonpositive weight.");
    }
    catch (ArgumentOutOfRangeException) { }
}
DeliveryMethod method = "Express";
DeliveryMethod miss = "express";
if (!ReferenceEquals(status, OrderStatus.Submitted) || limit.Value != 100m ||
    lane.Value != "Bulk" || found || missing is not null ||
    !statuses.SequenceEqual([OrderStatus.Draft, OrderStatus.Submitted]) ||
    !ReferenceEquals(method, DeliveryMethod.Express) || miss is not null ||
    method.LeadTimeDays != 1 || !ReferenceEquals(DeliveryMethod.GetById(2), method))
{
    throw new InvalidOperationException("The smart enumeration lookup did not match the declaration.");
}
var json = JsonSerializer.Serialize(method, DefaultJsonSerializerOptions.Create());
var restored = JsonSerializer.Deserialize<DeliveryMethod>(json, DefaultJsonSerializerOptions.Create());
if (restored.Id != method.Id || restored.Value != method.Value || restored.LeadTimeDays != method.LeadTimeDays ||
    restored.BaseFeeEur != method.BaseFeeEur || restored.PricePerKilogramEur != method.PricePerKilogramEur ||
    restored.Quote(2m) != shippingFee || restored.EstimateArrival(dispatchedOn) != expectedArrival)
{
    throw new InvalidOperationException("The smart enumeration metadata did not round-trip.");
}
var options = DefaultJsonSerializerOptions.Create();
var restoredStatus = JsonSerializer.Deserialize<OrderStatus>(JsonSerializer.Serialize(status, options), options);
var restoredLimit = JsonSerializer.Deserialize<ApprovalLimit>(JsonSerializer.Serialize(limit, options), options);
var restoredLane = JsonSerializer.Deserialize<ReceivingLane>(JsonSerializer.Serialize(lane, options), options);
if (restoredStatus.Id != status.Id || restoredStatus.Value != status.Value ||
    restoredLimit.Id != limit.Id || restoredLimit.Value != limit.Value ||
    restoredLane.Id != lane.Id || restoredLane.Value != lane.Value)
{
    throw new InvalidOperationException("The handwritten smart enumeration variants did not round-trip.");
}
"""
        verify_project(
            directory, "Enumerations", enumerations,
            [ROOT / "src/Common.Abstractions/Common.Abstractions.csproj",
             ROOT / "src/Common.Serialization/Common.Serialization.csproj"],
            imports=["BridgingIT.DevKit.Common", "System.Text.Json"],
            analyzer=ROOT / "src/Domain.CodeGen/Domain.CodeGen.csproj",
            expected=[],
        )
        serialization = read_snippets("common-serialization.md", "enumeration-source")
        serialization["Serialization.cs"] += """
if (json != "2" || !ReferenceEquals(status, PurchaseOrderStatus.Submitted) ||
    status.Description != "Awaiting an approval decision." || statuses.Count != 3 || statuses[1] is not null)
{
    throw new InvalidOperationException("The smart enumeration JSON did not round-trip.");
}
"""
        verify_project(
            directory, "Serialization", serialization,
            [model_project, ROOT / "src/Common.Serialization/Common.Serialization.csproj"],
            imports=["System.Text.Json", "BridgingIT.DevKit.Common", "Fictional.Purchasing"],
            expected=[],
        )
        value_objects = read_snippets("common-serialization.md", "factory-source")
        value_objects.update(read_snippets("features-domain-valueobjects.md", "factory-source"))
        value_objects["ValueObjectSerialization.cs"] += """
var restoredQuantity = JsonSerializer.Deserialize<OrderedQuantity>(JsonSerializer.Serialize(quantity.Value, options), options);
if (quantity.IsFailure || restoredQuantity.Value != 2 || limits.Min != 0m || limits.Max != 250m)
{
    throw new InvalidOperationException("The value-object JSON did not round-trip.");
}
var restoredMailbox = JsonSerializer.Deserialize<EmailAddress>(JsonSerializer.Serialize(email.Value, options), options);
if (email.IsFailure || restoredMailbox.Value != "Buyer@example.com")
{
    throw new InvalidOperationException("The email address did not round-trip.");
}
var money = Money.Create(12.50m, Currency.Euro);
var restoredMoney = JsonSerializer.Deserialize<Money>(JsonSerializer.Serialize(money, options), options);
var address = DeliveryAddress.Create(" Main Street ", " 12345 ").Value;
var restoredAddress = JsonSerializer.Deserialize<DeliveryAddress>(JsonSerializer.Serialize(address, options), options);
if (restoredMoney.Amount != money.Amount || restoredMoney.Currency.Code != "EUR" ||
    restoredAddress.Street != "Main Street" || restoredAddress.PostalCode != "12345")
{
    throw new InvalidOperationException("The monetary or multi-component value object did not round-trip.");
}
"""
        verify_project(
            directory, "ValueObjectSerialization", value_objects,
            [model_project, ROOT / "src/Common.Serialization/Common.Serialization.csproj"],
            imports=["System.Text.Json", "BridgingIT.DevKit.Common", "BridgingIT.DevKit.Domain.Model", "Fictional.Purchasing"],
            expected=[],
        )
        value_guide = read_snippets("features-domain-valueobjects.md", "value-object-source")
        usages = [value_guide.pop(name) for name in
                  ("QuantityUsage.cs", "EmailAddressUsage.cs", "MoneyUsage.cs", "TextAndLinkUsage.cs",
                   "PercentageUsage.cs", "ExchangeRateUsage.cs", "TimeIntervalUsage.cs", "LocationUsage.cs",
                   "RangeUsage.cs", "ListUsage.cs")]
        value_guide.update(read_snippets("features-domain-valueobjects.md", "factory-source"))
        value_guide["ValueObjectUsage.cs"] = "\n\n".join(usages) + """
if (quantity.IsFailure || quantity.Value != OrderedQuantity.Create(2).Value ||
    !(quantity.Value < OrderedQuantity.Create(3).Value) || invalidQuantity.IsSuccess ||
    email.IsFailure || email.Value.Value != "Buyer@xn--bcher-kva.example" ||
    totalEur != 25m || currencyCode != "EUR" || !emptyBalance.IsZero() ||
    limits.IsFailure || !limits.Value.Contains(250m) ||
    !limits.Value.Overlaps(InclusiveRange<decimal>.Create(250m, 500m).Value) ||
    receiptUnits.IsFailure || !receiptUnits.Value.SequenceEqual([2, 1, 2]))
{
    throw new InvalidOperationException("The value-object guide did not preserve its value contracts.");
}
var address = DeliveryAddress.Create(" Main Street ", " 12345 ").Value;
var options = DefaultJsonSerializerOptions.Create();
var restoredAddress = JsonSerializer.Deserialize<DeliveryAddress>(JsonSerializer.Serialize(address, options), options);
var method = ReceivingMethod.FromKey("Courier");
var restoredMethod = JsonSerializer.Deserialize<ReceivingMethod>(JsonSerializer.Serialize(method, options), options);
if (restoredAddress != address || restoredAddress.Street != "Main Street" ||
    !ReferenceEquals(method, ReceivingMethod.Courier) || !ReferenceEquals(restoredMethod, method) ||
    ReceivingMethod.FromKey("Unknown") is not null)
{
    throw new InvalidOperationException("The general and legacy value-object examples did not round-trip.");
}
if (productName.IsFailure || productName.Value.Value != "Packing tape" || catalogLink.IsFailure ||
    catalogLink.Value.Value != "https://supplier.example/Orders#details" || discount.IsFailure ||
    discount.Value.Of(quote.Amount) != 3.75m || discount.Value.Decrease(quote.Amount) != 21.25m ||
    exchange.IsFailure || exchange.Value.Convert(quote, 2, MidpointRounding.ToEven).Value.Amount != 27m ||
    deliveryWindow.IsFailure || !deliveryWindow.Value.Contains(deliveryStart) ||
    deliveryWindow.Value.Contains(deliveryStart.AddHours(2)) || destination.IsFailure ||
    destination.Value.Value != "DE" || destination.Value.Name != "Germany" ||
    warehouse.IsFailure || warehouse.Value.Latitude != 52.52)
{
    throw new InvalidOperationException("The new general-purpose value-object examples did not preserve their contracts.");
}
foreach (var value in new object[] { productName.Value, catalogLink.Value, discount.Value, exchange.Value,
    deliveryWindow.Value, destination.Value, warehouse.Value })
{
    var restored = JsonSerializer.Deserialize(JsonSerializer.Serialize(value, value.GetType(), options), value.GetType(), options);
    if (!value.Equals(restored))
    {
        throw new InvalidOperationException("A documented general-purpose value object did not round-trip.");
    }
}
"""
        verify_project(
            directory, "ValueObjects", value_guide,
            [ROOT / "src/Domain/Domain.csproj", ROOT / "src/Common.Serialization/Common.Serialization.csproj"],
            imports=["BridgingIT.DevKit.Common", "BridgingIT.DevKit.Domain.Model", "System.Text.Json"],
            expected=[],
        )


if __name__ == "__main__":
    main()
