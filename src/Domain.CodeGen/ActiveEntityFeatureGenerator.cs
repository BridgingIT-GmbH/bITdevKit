// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license
namespace BridgingIT.DevKit.Domain;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable RS1036 // Specify analyzer banned API enforcement setting
#pragma warning disable RS1042 // Implementations of this interface are not allowed
#pragma warning disable RS1038 // Compiler extensions should be implemented in assemblies with compiler-provided references
#pragma warning disable RS2008 // Generator diagnostics ship with the DevKit package
/// <summary>
/// Generates opt-in query and forwarding members for ActiveEntity models.
/// </summary>
/// <example><code>[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl)] public partial class Ticket : ActiveEntity&lt;Ticket, int&gt; { }</code></example>
[Generator]
public class ActiveEntityFeatureGenerator : IIncrementalGenerator
{
    private static readonly DiagnosticDescriptor InvalidTarget = new("BDKAE001", "Unsupported ActiveEntity target",
        "'{0}' must be a non-generic, top-level partial class derived from ActiveEntity with itself as the entity type",
        "ActiveEntity", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidFlags = new("BDKAE002", "Unsupported ActiveEntity features",
        "'{0}' specifies unknown ActiveEntity feature flags", "ActiveEntity", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private readonly List<IActiveEntityFeature> features =
    [
        new ConventionFinderFeature(),
        new SpecificationFeature(),
        new QueryDslFeature(),
        new ParentQueryFeature(),
        new ForwarderFeature()
    ];

    /// <summary>
    /// Executes the initialize operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    public void Initialize(IncrementalGeneratorInitializationContext context)
    {
        // Collect candidate classes with attributes
        var classDeclarations = context.SyntaxProvider
            .CreateSyntaxProvider(
                predicate: static (s, _) => s is ClassDeclarationSyntax cds && cds.AttributeLists.Count > 0,
                transform: static (ctx, _) => (ClassDeclarationSyntax)ctx.Node)
            .Where(cds => cds is not null);

        // Combine with compilation
        var compilationAndClasses = context.CompilationProvider.Combine(classDeclarations.Collect());

        // Register source output
        context.RegisterSourceOutput(compilationAndClasses, (spc, source) =>
        {
            var (compilation, classes) = source;

            var valueObjectSymbol = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.Model.ValueObject");
            var enumerationSymbol = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Common.Enumeration`2")
                ?? compilation.GetTypeByMetadataName("BridgingIT.DevKit.Common.Enumeration");
            var featureAttribute = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.ActiveEntityFeaturesAttribute");
            if (featureAttribute is null)
            {
                return;
            }

            var featureContext = new FeatureGenerationContext(valueObjectSymbol, enumerationSymbol);
            var generated = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
            foreach (var classDecl in classes)
            {
                var model = compilation.GetSemanticModel(classDecl.SyntaxTree);
                if (model.GetDeclaredSymbol(classDecl) is not { } classSymbol || !generated.Add(classSymbol))
                {
                    continue;
                }

                var attr = classSymbol.GetAttributes()
                    .FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, featureAttribute));

                if (attr == null)
                {
                    continue;
                }

                var enabledFeatures = ActiveEntityFeatures.All;
                if (attr.ConstructorArguments.Length > 0 && attr.ConstructorArguments[0].Value is int enumValue)
                {
                    enabledFeatures = (ActiveEntityFeatures)enumValue;
                }

                if (enabledFeatures == ActiveEntityFeatures.None)
                {
                    continue;
                }

                var location = attr.ApplicationSyntaxReference?.GetSyntax(spc.CancellationToken).GetLocation() ?? classDecl.Identifier.GetLocation();
                if ((enabledFeatures & ~ActiveEntityFeatures.All) != 0)
                {
                    spc.ReportDiagnostic(Diagnostic.Create(InvalidFlags, location, classSymbol.Name));
                    continue;
                }

                var activeEntityBase = FeatureGenerationContext.FindEntityBase(classSymbol);
                if (activeEntityBase is null || classSymbol.ContainingType is not null || classSymbol.IsGenericType
                    || !classDecl.Modifiers.Any(SyntaxKind.PartialKeyword) || classDecl.Modifiers.Any(SyntaxKind.FileKeyword)
                    || !SymbolEqualityComparer.Default.Equals(activeEntityBase.TypeArguments[0], classSymbol))
                {
                    spc.ReportDiagnostic(Diagnostic.Create(InvalidTarget, location, classSymbol.Name));
                    continue;
                }

                foreach (var feature in this.features)
                {
                    feature.Generate(spc, compilation, classSymbol, enabledFeatures, featureContext);
                }
            }
        });
    }

}

/// <summary>
/// Represents forwarder feature.
/// </summary>
public class ForwarderFeature : IActiveEntityFeature
{
    /// <summary>
    /// Gets the features.
    /// </summary>
    public ActiveEntityFeatures Features => ActiveEntityFeatures.Forwarders;

    /// <summary>
    /// Executes the generate operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="compilation">The compilation used by the operation.</param>
    /// <param name="entityType">The name of the entity type.</param>
    /// <param name="enabledFeatures">The enabled features used by the operation.</param>
    /// <param name="featureContext">The feature context used by the operation.</param>
    public void Generate(SourceProductionContext context, Compilation compilation, INamedTypeSymbol entityType, ActiveEntityFeatures enabledFeatures, FeatureGenerationContext featureContext)
    {
        if (!enabledFeatures.HasFlag(this.Features))
        {
            return;
        }

        var entityBase = FeatureGenerationContext.FindEntityBase(entityType);
        var methods = featureContext.GetExtensions(compilation, context.CancellationToken)
            .Where(method => SymbolEqualityComparer.Default.Equals(method.Parameters[0].Type, entityBase))
            .ToArray();
        if (methods.Length == 0)
        {
            return;
        }

        var ns = entityType.ContainingNamespace.ToDisplayString();
        var namespaceDeclaration = entityType.ContainingNamespace.IsGlobalNamespace ? string.Empty : $"namespace {ns};";
        var entityName = entityType.Name;

        var sb = new StringBuilder($@"
// <auto-generated />
// source: ActiveEntityFeatureGenerator: ForwarderFeature
#nullable enable
{namespaceDeclaration}
    partial class {entityName}
    {{
");

        var emitted = new List<IMethodSymbol>();
        foreach (var method in methods)
        {
            if (method.IsGenericMethod || method.ReturnsByRef || method.ReturnsByRefReadonly
                || method.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
            {
                FeatureGenerationContext.ReportUnsupportedForwarder(context, method);
                continue;
            }

            var parametersToForward = method.Parameters.Skip(1);
            var members = entityType.GetMembers(method.Name);
            var collision = members.FirstOrDefault(member => member is not IMethodSymbol declared
                || (declared.Arity == 0 && SameParameters(declared.Parameters, parametersToForward)));
            if (collision is not null
                || featureContext.ConflictsWithGeneratedMember(entityType, method.Name, parametersToForward)
                || emitted.Any(other => other.Name == method.Name && SameParameters(other.Parameters.Skip(1), parametersToForward)))
            {
                FeatureGenerationContext.ReportCollision(context, collision ?? method, method.Name);
                continue;
            }

            emitted.Add(method);
            var typeFormat = SymbolDisplayFormat.FullyQualifiedFormat.AddMiscellaneousOptions(
                SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
            var signatureFormat = typeFormat.WithParameterOptions(
                SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeName |
                SymbolDisplayParameterOptions.IncludeDefaultValue | SymbolDisplayParameterOptions.IncludeParamsRefOut);
            var returnType = method.ReturnType.ToDisplayString(typeFormat);
            var methodName = "@" + method.Name;
            var parameters = string.Join(", ", method.Parameters.Skip(1).Select(p => p.ToDisplayString(signatureFormat)));
            var args = string.Join(", ", method.Parameters.Skip(1).Select(p => p.RefKind switch
            {
                RefKind.Ref => $"ref @{p.Name}",
                RefKind.Out => $"out @{p.Name}",
                RefKind.In => $"in @{p.Name}",
                _ => $"@{p.Name}"
            }));
            var firstParamType = method.Parameters[0].Type.ToDisplayString(typeFormat);
            var extensionType = method.ContainingType.ToDisplayString(typeFormat);
            var forwardedArgs = args.Length == 0 ? $"({firstParamType})null!" : $"({firstParamType})null!, {args}";

            sb.AppendLine($@"
        public static {returnType} {methodName}({parameters}) =>
            {extensionType}.{methodName}({forwardedArgs});
");
        }

        sb.AppendLine("    }");

        context.AddSource($"{entityType.ToDisplayString()}.ActiveEntityForwarders.g.cs", sb.ToString());
    }

    private static bool SameParameters(IEnumerable<IParameterSymbol> left, IEnumerable<IParameterSymbol> right)
    {
        var leftParameters = left.ToArray();
        var rightParameters = right.ToArray();
        return leftParameters.Length == rightParameters.Length
            && leftParameters.Zip(rightParameters, (a, b) => SymbolEqualityComparer.Default.Equals(a.Type, b.Type)
                && (a.RefKind == RefKind.None) == (b.RefKind == RefKind.None)).All(equal => equal);
    }
}

/// <summary>
/// Generates convention-based finder methods for each supported property of the entity.
/// Example: For a property "string FirstName", it generates:
///   public static Task&lt;Result&lt;IEnumerable&lt;TEntity&gt;&gt;&gt; FindAllByFirstNameAsync(string value, ...)
///   public static Task&lt;Result&lt;TEntity&gt;&gt; FindOneByFirstNameAsync(string value, ...)
/// </summary>
/// <example><code>var customers = await Customer.FindAllByFirstNameAsync("Ada");</code></example>
public class ConventionFinderFeature : IActiveEntityFeature
{
    /// <summary>
    /// Gets the features.
    /// </summary>
    public ActiveEntityFeatures Features => ActiveEntityFeatures.ConventionFinders;

    /// <summary>
    /// Executes the generate operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="compilation">The compilation used by the operation.</param>
    /// <param name="entityType">The name of the entity type.</param>
    /// <param name="enabledFeatures">The enabled features used by the operation.</param>
    /// <param name="featureContext">The feature context used by the operation.</param>
    /// <example><code>feature.Generate(output, compilation, entity, ActiveEntityFeatures.ConventionFinders, context);</code></example>
    public void Generate(SourceProductionContext context, Compilation compilation, INamedTypeSymbol entityType, ActiveEntityFeatures enabledFeatures, FeatureGenerationContext featureContext)
    {
        if (!enabledFeatures.HasFlag(this.Features))
        {
            return;
        }

        var ns = entityType.ContainingNamespace.ToDisplayString();
        var namespaceDeclaration = entityType.ContainingNamespace.IsGlobalNamespace ? string.Empty : $"namespace {ns};";
        var entityName = entityType.Name;
        var tIdType = FeatureGenerationContext.GetIdTypeName(entityType);
        var contextType = FeatureGenerationContext.GetContextType(compilation, entityType);
        var findOptionsType = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.Repositories.FindOptions`1")
            ?.Construct(entityType);
        var cancellationTokenType = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");

        var sb = new StringBuilder($@"
// <auto-generated />
// source: ActiveEntityFeatureGenerator: ConventionFinderFeature
#nullable enable
{namespaceDeclaration}
    using BridgingIT.DevKit.Common;
    using BridgingIT.DevKit.Domain;
    using BridgingIT.DevKit.Domain.Repositories;
    using System.Collections.Generic;
    using System.Threading; // Added for CancellationToken
    using System.Threading.Tasks; // Added for Task

    partial class {entityName}
    {{
");

        foreach (var prop in featureContext.GetQueryableProperties(compilation, entityType, this.Features))
        {
            var propName = prop.Name;
            var parameterTypeName = FeatureGenerationContext.GetTypeName(prop.Type);
            ITypeSymbol[] ambientSignature = [prop.Type, findOptionsType, cancellationTokenType];
            ITypeSymbol[] explicitSignature = [contextType, prop.Type, findOptionsType, cancellationTokenType];
            if (FeatureGenerationContext.HasMethodCollision(context, entityType, $"FindAllBy{propName}Async", ambientSignature, explicitSignature)
                | FeatureGenerationContext.HasMethodCollision(context, entityType, $"FindOneBy{propName}Async", ambientSignature, explicitSignature))
            {
                continue;
            }

            featureContext.ReserveGeneratedMember(entityType, $"FindAllBy{propName}Async", ambientSignature, explicitSignature);
            featureContext.ReserveGeneratedMember(entityType, $"FindOneBy{propName}Async", ambientSignature, explicitSignature);

            // --- FindAllBy{PropName}Async Overloads ---
            sb.AppendLine($@"
        /// <summary>
        /// Finds all {entityName} entities where {propName} equals the given value.
        /// </summary>
        public static Task<Result<IEnumerable<{entityName}>>> FindAllBy{propName}Async({parameterTypeName} value, FindOptions<{entityName}>? options = null, CancellationToken ct = default) =>
            FindAllBy{propName}Async(context: null, value, options, ct); // Calls context-aware overload with null context
");

            sb.AppendLine($@"
        /// <summary>
        /// Finds all {entityName} entities where {propName} equals the given value using the specified context.
        /// </summary>
        public static Task<Result<IEnumerable<{entityName}>>> FindAllBy{propName}Async(global::BridgingIT.DevKit.Domain.ActiveEntityContext<{entityName}, {tIdType}>? context, {parameterTypeName} value, FindOptions<{entityName}>? options = null, CancellationToken ct = default) =>
            FindAllAsync(context, new global::BridgingIT.DevKit.Domain.Specification<{entityName}>(e => e.@{propName} == value), options, ct);
");

            // --- FindOneBy{PropName}Async Overloads ---
            sb.AppendLine($@"
        /// <summary>
        /// Finds a single {entityName} entity where {propName} equals the given value.
        /// </summary>
        public static Task<Result<{entityName}>> FindOneBy{propName}Async({parameterTypeName} value, FindOptions<{entityName}>? options = null, CancellationToken ct = default) =>
            FindOneBy{propName}Async(context: null, value, options, ct); // Calls context-aware overload with null context
");

            sb.AppendLine($@"
        /// <summary>
        /// Finds a single {entityName} entity where {propName} equals the given value using the specified context.
        /// </summary>
        public static Task<Result<{entityName}>> FindOneBy{propName}Async(global::BridgingIT.DevKit.Domain.ActiveEntityContext<{entityName}, {tIdType}>? context, {parameterTypeName} value, FindOptions<{entityName}>? options = null, CancellationToken ct = default) =>
            FindOneAsync(context, new global::BridgingIT.DevKit.Domain.Specification<{entityName}>(e => e.@{propName} == value), options, ct);
");
        }

        sb.AppendLine("    }");
        context.AddSource($"{entityType.ToDisplayString()}.ActiveEntityConventionFinders.g.cs", sb.ToString());
    }
}

/// <summary>
/// Generates a static Specifications class for the entity.
/// Example:
///   public static class Specifications {
///       public static Specification&lt;Customer&gt; IsActiveEquals(bool value) => new(c => c.IsActive == value);
///   }
/// </summary>
/// <example><code>var active = Customer.Specifications.IsActiveEquals(true);</code></example>
public class SpecificationFeature : IActiveEntityFeature
{
    /// <summary>
    /// Gets the features.
    /// </summary>
    public ActiveEntityFeatures Features => ActiveEntityFeatures.Specifications;

    /// <summary>
    /// Executes the generate operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="compilation">The compilation used by the operation.</param>
    /// <param name="entityType">The name of the entity type.</param>
    /// <param name="enabledFeatures">The enabled features used by the operation.</param>
    /// <param name="featureContext">The feature context used by the operation.</param>
    /// <example><code>feature.Generate(output, compilation, entity, ActiveEntityFeatures.Specifications, context);</code></example>
    public void Generate(SourceProductionContext context, Compilation compilation, INamedTypeSymbol entityType, ActiveEntityFeatures enabledFeatures, FeatureGenerationContext featureContext)
    {
        if (!enabledFeatures.HasFlag(this.Features) || FeatureGenerationContext.HasCollision(context, entityType, "Specifications"))
        {
            return;
        }

        featureContext.ReserveGeneratedMember(entityType, "Specifications");

        var ns = entityType.ContainingNamespace.ToDisplayString();
        var namespaceDeclaration = entityType.ContainingNamespace.IsGlobalNamespace ? string.Empty : $"namespace {ns};";
        var entityName = entityType.Name;

        var sb = new StringBuilder($@"
// <auto-generated />
// source: ActiveEntityFeatureGenerator: SpecificationFeature
#nullable enable
{namespaceDeclaration}
    partial class {entityName}
    {{
        /// <summary>
        /// Provides reusable specifications for querying {entityName}.
        /// </summary>
        public static class Specifications
        {{
");

        var signatures = new Dictionary<string, HashSet<ITypeSymbol>>(StringComparer.Ordinal);
        foreach (var prop in featureContext.GetQueryableProperties(compilation, entityType, this.Features))
        {
            var propName = prop.Name;
            var underlyingType = FeatureGenerationContext.UnwrapNullable(prop.Type);
            var member = $"e.@{propName}";

            AddMember("Equals", prop.Type, $"{member} == value", "equals the given value");
            AddMember("NotEquals", prop.Type, $"{member} != value", "does not equal the given value");

            if (prop.Type.IsReferenceType || !SymbolEqualityComparer.Default.Equals(prop.Type, underlyingType))
            {
                AddMember("IsNull", null, $"{member} == null", "is null");
                AddMember("IsNotNull", null, $"{member} != null", "is not null");
            }

            if (underlyingType.SpecialType == SpecialType.System_String)
            {
                var stringParameter = underlyingType.WithNullableAnnotation(NullableAnnotation.NotAnnotated);
                AddMember("IsEmpty", null, $"string.IsNullOrEmpty({member})");
                AddMember("IsNotEmpty", null, $"!string.IsNullOrEmpty({member})");
                AddMember("Contains", stringParameter, $"{member} != null && {member}.Contains(value)");
                AddMember("DoesNotContain", stringParameter, $"{member} == null || !{member}.Contains(value)");
                AddMember("StartsWith", stringParameter, $"{member} != null && {member}.StartsWith(value)");
                AddMember("DoesNotStartWith", stringParameter, $"{member} == null || !{member}.StartsWith(value)");
                AddMember("EndsWith", stringParameter, $"{member} != null && {member}.EndsWith(value)");
                AddMember("DoesNotEndWith", stringParameter, $"{member} == null || !{member}.EndsWith(value)");
            }

            if (this.IsFullyComparable(underlyingType))
            {
                AddMember("GreaterThan", prop.Type, $"{member} > value");
                AddMember("GreaterThanOrEquals", prop.Type, $"{member} >= value");
                AddMember("LessThan", prop.Type, $"{member} < value");
                AddMember("LessThanOrEquals", prop.Type, $"{member} <= value");
            }

            void AddMember(string suffix, ITypeSymbol parameter, string predicate, string description = null)
            {
                var name = propName + suffix;
                if (!signatures.TryGetValue(name, out var overloads))
                {
                    overloads = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
                    signatures.Add(name, overloads);
                }

                // A null parameter represents a property, which cannot share its name with a method.
                if (overloads.Contains(null) || (parameter is null && overloads.Count > 0) || !overloads.Add(parameter))
                {
                    FeatureGenerationContext.ReportCollision(context, prop, name);
                    return;
                }

                sb.AppendLine();
                if (description is not null)
                {
                    sb.AppendLine($@"            /// <summary>
            /// Specification for when {propName} {description}.
            /// </summary>");
                }

                var parameters = parameter is null ? string.Empty : $"({FeatureGenerationContext.GetTypeName(parameter)} value)";
                sb.AppendLine($@"            public static global::BridgingIT.DevKit.Domain.Specification<{entityName}> {name}{parameters} =>
                new(e => {predicate});");
            }
        }

        sb.AppendLine("        }\n    }");

        context.AddSource($"{entityType.ToDisplayString()}.ActiveEntitySpecifications.g.cs", sb.ToString());
    }

    private bool IsFullyComparable(ITypeSymbol type)
    {
        var typeName = type.ToDisplayString();

        return type.SpecialType == SpecialType.System_Int32 ||
               type.SpecialType == SpecialType.System_Int64 ||
               type.SpecialType == SpecialType.System_Double ||
               type.SpecialType == SpecialType.System_Single ||
               type.SpecialType == SpecialType.System_Decimal ||
               type.SpecialType == SpecialType.System_DateTime ||
               typeName == "System.DateTimeOffset" ||
               typeName == "System.DateOnly" ||
               typeName == "System.TimeOnly";
    }
}

/// <summary>
/// Generates a fluent Query DSL for ActiveEntity entities.
/// Example:
/// var customers = await Customer.Query()
///     .Where(c => c.LastName == "Doe")
///     .OrderBy(c => c.FirstName)
///     .Include(c => c.Orders)
///     .ToPagedListAsync();
/// </summary>
public class QueryDslFeature : IActiveEntityFeature
{
    /// <summary>
    /// Gets the features.
    /// </summary>
    public ActiveEntityFeatures Features => ActiveEntityFeatures.QueryDsl;

    /// <summary>
    /// Executes the generate operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="compilation">The compilation used by the operation.</param>
    /// <param name="entityType">The name of the entity type.</param>
    /// <param name="enabledFeatures">The enabled features used by the operation.</param>
    /// <param name="featureContext">The feature context used by the operation.</param>
    public void Generate(SourceProductionContext context, Compilation compilation, INamedTypeSymbol entityType, ActiveEntityFeatures enabledFeatures, FeatureGenerationContext featureContext)
    {
        if (!enabledFeatures.HasFlag(this.Features))
        {
            return;
        }

        var ns = entityType.ContainingNamespace.ToDisplayString();
        var namespaceDeclaration = entityType.ContainingNamespace.IsGlobalNamespace ? string.Empty : $"namespace {ns};";
        var entityName = entityType.Name;
        var contextType = FeatureGenerationContext.GetContextType(compilation, entityType);
        if (FeatureGenerationContext.HasMethodCollision(context, entityType, "Query", [], [contextType])
            | FeatureGenerationContext.HasCollision(context, entityType, $"{entityName}Query"))
        {
            return;
        }

        featureContext.ReserveGeneratedMember(entityType, "Query", [], [contextType]);
        featureContext.ReserveGeneratedMember(entityType, $"{entityName}Query");

        var tIdType = FeatureGenerationContext.GetIdTypeName(entityType);

        var sb = new StringBuilder($@"
// <auto-generated />
// source: ActiveEntityFeatureGenerator: QueryDslFeature
{namespaceDeclaration}
    using BridgingIT.DevKit.Common;
    using BridgingIT.DevKit.Domain;
    using BridgingIT.DevKit.Domain.Repositories;
    using System;
    using System.Collections.Generic;
    using System.Linq.Expressions;
    using System.Threading;
    using System.Threading.Tasks;

    partial class {entityName}
    {{
        /// <summary>
        /// Starts a fluent query for {entityName}.
        /// </summary>
        /// <example>
        /// var customers = await {entityName}.Query()
        ///     .Where(c => c.LastName == ""Doe"")
        ///     .OrderBy(c => c.FirstName)
        ///     .Include(c => c.Orders).ToPagedListAsync();
        /// </example>
        public static {entityName}Query Query() => new {entityName}Query();

        /// <summary>Starts a query using an explicit ActiveEntity context.</summary>
        /// <example><code>var result = await {entityName}.Query(context).ToListAsync();</code></example>
        public static {entityName}Query Query(ActiveEntityContext<{entityName}, {tIdType}> context) => new {entityName}Query(context);

        /// <summary>
        /// Provides a fluent DSL for querying {entityName}.
        /// </summary>
        public class {entityName}Query : ActiveEntityQueryBase<{entityName}, {tIdType}>
        {{
            private readonly ActiveEntityContext<{entityName}, {tIdType}> context;

            /// <summary>Starts a query that resolves its context when executed.</summary>
            public {entityName}Query() {{ }}

            /// <summary>Starts a query that reuses the supplied context.</summary>
            public {entityName}Query(ActiveEntityContext<{entityName}, {tIdType}> context) => this.context = context;

            protected override Task<Result<IEnumerable<{entityName}>>> FindAllInternal(
                IEnumerable<ISpecification<{entityName}>> specs,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.FindAllAsync(this.context, specs, options, ct);

            protected override Task<ResultPaged<{entityName}>> FindAllPagedInternal(
                IEnumerable<ISpecification<{entityName}>> specs,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.FindAllPagedAsync(this.context, specs, options, ct);

            protected override Task<Result<IEnumerable<{tIdType}>>> FindAllIdsInternal(
                IEnumerable<ISpecification<{entityName}>> specs,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.FindAllIdsAsync(this.context, specs, options, ct);

            protected override Task<ResultPaged<{tIdType}>> FindAllIdsPagedInternal(
                IEnumerable<ISpecification<{entityName}>> specs,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.FindAllIdsPagedAsync(this.context, specs, options, ct);

            protected override Task<Result<{entityName}>> FindOneInternal(
                IEnumerable<ISpecification<{entityName}>> specs,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.FindOneAsync(this.context, specs, options, ct);

            protected override Task<Result<bool>> ExistsInternal(
                IEnumerable<ISpecification<{entityName}>> specs,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.ExistsAsync(this.context, specs, options, ct);

            protected override Task<Result<long>> CountInternal(
                IEnumerable<ISpecification<{entityName}>> specs,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.CountAsync(this.context, specs, options, ct);

            protected override Task<Result<IEnumerable<TProjection>>> ProjectAllInternal<TProjection>(
                IEnumerable<ISpecification<{entityName}>> specs,
                Expression<Func<{entityName}, TProjection>> projection,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.ProjectAllAsync(this.context, specs, projection, options, ct);

            protected override Task<ResultPaged<TProjection>> ProjectAllPagedInternal<TProjection>(
                IEnumerable<ISpecification<{entityName}>> specs,
                Expression<Func<{entityName}, TProjection>> projection,
                FindOptions<{entityName}> options,
                CancellationToken ct) =>
                {entityName}.ProjectAllPagedAsync(this.context, specs, projection, options, ct);
        }}
    }}
");

        context.AddSource($"{entityType.ToDisplayString()}.ActiveEntityQueryDsl.g.cs", sb.ToString());
    }
}
#pragma warning restore RS1042
#pragma warning restore RS1036
#pragma warning restore RS1035
#pragma warning restore RS1038

/// <summary>
/// Defines the supported active entity features values.
/// </summary>
/// <example><code>[ActiveEntityFeatures(ActiveEntityFeatures.QueryDsl | ActiveEntityFeatures.ParentQueries)]</code></example>
[Flags]
public enum ActiveEntityFeatures
{
    /// <summary>
    /// Represents the none value.
    /// </summary>
    None = 0,
    /// <summary>
    /// Represents the forwarders value.
    /// </summary>
    Forwarders = 1 << 0,
    /// <summary>
    /// Represents the convention finders value.
    /// </summary>
    ConventionFinders = 1 << 1,
    /// <summary>
    /// Represents the specifications value.
    /// </summary>
    Specifications = 1 << 2,
    /// <summary>
    /// Represents the query dsl value.
    /// </summary>
    QueryDsl = 1 << 3,
    /// <summary>
    /// Generates explicitly declared parent-scoped query extensions.
    /// </summary>
    /// <example><code>[ActiveEntityFeatures(ActiveEntityFeatures.ParentQueries)]</code></example>
    ParentQueries = 1 << 4,

    /// <summary>Enables every ActiveEntity generation feature.</summary>
    All = Forwarders | ConventionFinders | Specifications | QueryDsl | ParentQueries
}

/// <summary>
/// Identifies a declaration with active entity features metadata.
/// </summary>
/// <param name="features">The features used by the operation.</param>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class ActiveEntityFeaturesAttribute(ActiveEntityFeatures features = ActiveEntityFeatures.All) : Attribute
{
    /// <summary>
    /// Gets the features.
    /// </summary>
    public ActiveEntityFeatures Features { get; } = features;
}

/// <summary>Excludes a property from the selected ActiveEntity generation features that generate members from properties.</summary>
/// <param name="features">The features to skip for this property. Defaults to all features.</param>
/// <example><code>[ActiveEntityIgnore(ActiveEntityFeatures.ConventionFinders)] public int Visits { get; set; }</code></example>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class ActiveEntityIgnoreAttribute(ActiveEntityFeatures features = ActiveEntityFeatures.All) : Attribute
{
    /// <summary>Gets the features excluded for this property.</summary>
    /// <example><code>var excluded = new ActiveEntityIgnoreAttribute(ActiveEntityFeatures.Specifications).Features;</code></example>
    public ActiveEntityFeatures Features { get; } = features;
}

/// <summary>Generates an explicit child query from the foreign key on the annotated property.</summary>
/// <param name="parentType">The ActiveEntity type referenced by the foreign key.</param>
/// <param name="methodName">The generated query extension name.</param>
/// <example><code>[ActiveEntityParentQuery(typeof(Customer), "ForCustomer")] public CustomerId CustomerId { get; set; }</code></example>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = false)]
public sealed class ActiveEntityParentQueryAttribute(Type parentType, string methodName) : Attribute
{
    /// <summary>Gets the parent entity type.</summary>
    /// <example><code>var parent = attribute.ParentType;</code></example>
    public Type ParentType { get; } = parentType;

    /// <summary>Gets the name of the generated extension.</summary>
    /// <example><code>var name = attribute.MethodName;</code></example>
    public string MethodName { get; } = methodName;
}

/// <summary>Generates typed queries that select children by their parent key.</summary>
/// <example><code>var orders = Order.Query(context).ForCustomer(customerId);</code></example>
public sealed class ParentQueryFeature : IActiveEntityFeature
{
    private static readonly DiagnosticDescriptor InvalidParentQuery = new("BDKAE005", "Invalid ActiveEntity parent query",
        "'{0}' requires a public readable foreign key that matches the parent ActiveEntity key and a valid extension method name",
        "ActiveEntity", DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <inheritdoc />
    public ActiveEntityFeatures Features => ActiveEntityFeatures.ParentQueries;

    /// <inheritdoc />
    public void Generate(SourceProductionContext context, Compilation compilation, INamedTypeSymbol entityType,
        ActiveEntityFeatures enabledFeatures, FeatureGenerationContext featureContext)
    {
        if ((enabledFeatures & this.Features) == 0)
        {
            return;
        }

        var attributeType = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.ActiveEntityParentQueryAttribute");
        if (attributeType is null)
        {
            return;
        }

        var queryBase = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.ActiveEntityQueryBase`2");
        var typedIdAttribute = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.Model.TypedEntityIdAttribute`1");
        var signatures = new HashSet<(string MethodName, string KeyType)>();
        var methods = new StringBuilder();
        var className = $"{entityType.Name}ParentQueries";
        var entityName = FeatureGenerationContext.GetTypeName(entityType);
        var entityId = FeatureGenerationContext.GetIdTypeName(entityType);
        var queryType = $"global::BridgingIT.DevKit.Domain.ActiveEntityQueryBase<{entityName}, {entityId}>";

        foreach (var property in FeatureGenerationContext.GetModelProperties(entityType))
        {
            var attribute = property.GetAttributes().FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attributeType));
            if (attribute is null || featureContext.IsPropertyIgnored(compilation, property, this.Features))
            {
                continue;
            }

            var location = attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? property.Locations.FirstOrDefault();
            var arguments = attribute.ConstructorArguments;
            var parent = arguments.Length == 2 ? arguments[0].Value as INamedTypeSymbol : null;
            var name = arguments.Length == 2 ? arguments[1].Value as string : null;
            if (property is not { IsStatic: false, IsIndexer: false, DeclaredAccessibility: Accessibility.Public, GetMethod.DeclaredAccessibility: Accessibility.Public }
                || string.IsNullOrEmpty(name) || !SyntaxFacts.IsValidIdentifier(name) || name.StartsWith("@", StringComparison.Ordinal)
                || SyntaxFacts.GetKeywordKind(name) != SyntaxKind.None || name == className
                || parent is null || parent.IsUnboundGenericType || !compilation.IsSymbolAccessibleWithin(parent, compilation.Assembly)
                || FeatureGenerationContext.FindEntityBase(parent) is not { } parentBase
                || !SymbolEqualityComparer.Default.Equals(parentBase.TypeArguments[0], parent)
                || !TryGetKeyType(parent, parentBase.TypeArguments[1], property.Type, typedIdAttribute, out var keyType))
            {
                context.ReportDiagnostic(Diagnostic.Create(InvalidParentQuery, location, property.Name));
                continue;
            }

            if (ConflictsWithQueryMethod(compilation, queryBase, name, parent, parentBase.TypeArguments[1], typedIdAttribute))
            {
                FeatureGenerationContext.ReportCollision(context, location, name);
                continue;
            }

            var existing = featureContext.GetExtensions(compilation, context.CancellationToken).FirstOrDefault(m =>
                m.Name == name && m.Arity == 0 && m.Parameters.Length == 2 && m.Parameters.All(p => p.RefKind == RefKind.None)
                && m.Parameters[0].Type is INamedTypeSymbol receiver
                && SymbolEqualityComparer.Default.Equals(receiver.OriginalDefinition, queryBase)
                && SymbolEqualityComparer.Default.Equals(receiver.TypeArguments[0], entityType)
                && FeatureGenerationContext.GetTypeName(receiver.TypeArguments[1]) == entityId
                && KeyMatches(m.Parameters[1].Type, parentBase.TypeArguments[1], parent, keyType)
                && SymbolEqualityComparer.Default.Equals(m.ContainingNamespace, entityType.ContainingNamespace));
            var existingClass = entityType.ContainingNamespace.GetTypeMembers(className, 0).FirstOrDefault();
            if (existing is not null || existingClass is not null || !signatures.Add((name, keyType)))
            {
                FeatureGenerationContext.ReportCollision(context, (ISymbol)existing ?? (ISymbol)existingClass ?? property, name);
                continue;
            }

            var access = entityType.DeclaredAccessibility == Accessibility.Public && IsPublicKey(parentBase.TypeArguments[1])
                ? "public" : "internal";
            methods.AppendLine($@"
    /// <summary>Selects records with the supplied parent key.</summary>
    /// <example><code>var children = query.{name}(parentId);</code></example>
    {access} static {queryType} {name}(this {queryType} q, {keyType} parentId) =>
        q.Where(o => o.@{property.Name} == parentId);");
        }

        if (methods.Length == 0)
        {
            return;
        }

        var ns = entityType.ContainingNamespace.IsGlobalNamespace ? string.Empty : $"namespace {entityType.ContainingNamespace.ToDisplayString()};";
        context.AddSource($"{entityType.ToDisplayString()}.ActiveEntityParentQueries.g.cs", $@"// <auto-generated />
{ns}

/// <summary>Parent-scoped queries for {entityType.Name}.</summary>
/// <example><code>var extensions = typeof({className});</code></example>
public static class {className}
{{{methods}
}}");
    }

    private static bool ConflictsWithQueryMethod(Compilation compilation, INamedTypeSymbol queryBase, string name,
        INamedTypeSymbol parent, ITypeSymbol parentKey, INamedTypeSymbol typedIdAttribute)
    {
        parentKey = FeatureGenerationContext.UnwrapNullable(parentKey);
        // Same-compilation IDs are error symbols until the ID generator emits their implicit conversions.
        var argumentType = parentKey.TypeKind == TypeKind.Error
            ? parent.GetAttributes().First(attribute =>
                SymbolEqualityComparer.Default.Equals(attribute.AttributeClass?.OriginalDefinition, typedIdAttribute))
                .AttributeClass.TypeArguments[0]
            : parentKey;

        return queryBase.GetMembers(name).OfType<IMethodSymbol>().Any(method =>
            method is { IsStatic: false, Arity: 0, DeclaredAccessibility: Accessibility.Public }
            && method.Parameters.Length > 0 && method.Parameters[0].RefKind == RefKind.None
            && method.Parameters.Skip(1).All(parameter => parameter.IsOptional || parameter.IsParams)
            && compilation.ClassifyCommonConversion(argumentType, method.Parameters[0].Type).IsImplicit);
    }

    private static bool TryGetKeyType(INamedTypeSymbol parent, ITypeSymbol parentKey, ITypeSymbol propertyType,
        INamedTypeSymbol typedIdAttribute, out string keyType)
    {
        parentKey = FeatureGenerationContext.UnwrapNullable(parentKey).WithNullableAnnotation(NullableAnnotation.NotAnnotated);
        keyType = FeatureGenerationContext.GetTypeName(parentKey);
        if (parentKey.TypeKind == TypeKind.Error)
        {
            var expectedName = TypedEntityIdClassGenerator.GetGeneratedIdName(parent.Name);
            if (parentKey.Name != expectedName || typedIdAttribute is null || !parent.GetAttributes().Any(a =>
                    SymbolEqualityComparer.Default.Equals(a.AttributeClass?.OriginalDefinition, typedIdAttribute)))
            {
                return false;
            }

            keyType = parent.ContainingNamespace.IsGlobalNamespace
                ? $"global::{expectedName}" : $"global::{parent.ContainingNamespace.ToDisplayString()}.{expectedName}";
        }

        return KeyMatches(FeatureGenerationContext.UnwrapNullable(propertyType), parentKey, parent, keyType);
    }

    private static bool KeyMatches(ITypeSymbol candidate, ITypeSymbol parentKey, INamedTypeSymbol parent, string qualifiedKey) =>
        parentKey.TypeKind != TypeKind.Error
            ? SymbolEqualityComparer.Default.Equals(candidate, parentKey)
            : candidate.TypeKind == TypeKind.Error && candidate.Name == parentKey.Name
                && (candidate.ContainingNamespace is not { IsGlobalNamespace: false }
                    || FeatureGenerationContext.GetTypeName(candidate) == qualifiedKey
                    || SymbolEqualityComparer.Default.Equals(candidate.ContainingNamespace, parent.ContainingNamespace));

    private static bool IsPublicKey(ITypeSymbol key)
    {
        for (var type = key; type is not null; type = type.ContainingType)
        {
            if (type.TypeKind != TypeKind.Error && type.DeclaredAccessibility != Accessibility.Public)
            {
                return false;
            }
        }

        return true;
    }
}

/// <summary>
/// Defines operations for i active entity feature.
/// </summary>
public interface IActiveEntityFeature
{
    /// <summary>
    /// Gets the features.
    /// </summary>
    ActiveEntityFeatures Features { get; }

    /// <summary>
    /// Executes the generate operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    /// <param name="compilation">The compilation used by the operation.</param>
    /// <param name="entityType">The name of the entity type.</param>
    /// <param name="enabledFeatures">The enabled features used by the operation.</param>
    /// <param name="featureContext">The feature context used by the operation.</param>
    void Generate(SourceProductionContext context, Compilation compilation, INamedTypeSymbol entityType, ActiveEntityFeatures enabledFeatures, FeatureGenerationContext featureContext);
}

/// <summary>
/// Shares symbol discovery and diagnostic reporting across a compilation's ActiveEntity features.
/// </summary>
/// <example><code>var context = new FeatureGenerationContext(valueObjectSymbol, enumerationSymbol);</code></example>
public class FeatureGenerationContext
{
    private static readonly DiagnosticDescriptor MemberCollision = new("BDKAE003", "Generated ActiveEntity member collision",
        "ActiveEntity cannot generate '{0}' because that member is already declared", "ActiveEntity",
        DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor UnsupportedForwarder = new("BDKAE004", "Unsupported ActiveEntity forwarder",
        "'{0}' must be an accessible, non-generic extension method without a ref return", "ActiveEntity",
        DiagnosticSeverity.Error, isEnabledByDefault: true);

    private readonly Dictionary<INamedTypeSymbol, Dictionary<string, ITypeSymbol[][]>> generatedMembers = new(SymbolEqualityComparer.Default);
    private INamedTypeSymbol ignoreAttribute;
    private IMethodSymbol[] extensions;

    /// <summary>
    /// Initializes a new instance of the <c>FeatureGenerationContext</c> class.
    /// </summary>
    /// <param name="valueObjectSymbol">The value object symbol used by the operation.</param>
    /// <param name="enumerationSymbol">The enumeration symbol used by the operation.</param>
    public FeatureGenerationContext(INamedTypeSymbol valueObjectSymbol, INamedTypeSymbol enumerationSymbol)
    {
        this.ValueObjectSymbol = valueObjectSymbol;
        this.EnumerationSymbol = enumerationSymbol;
    }

    /// <summary>
    /// Gets the value object symbol.
    /// </summary>
    public INamedTypeSymbol ValueObjectSymbol { get; }

    /// <summary>
    /// Gets the enumeration symbol.
    /// </summary>
    public INamedTypeSymbol EnumerationSymbol { get; }

    /// <summary>Finds the constructed ActiveEntity base type for a model.</summary>
    /// <example><code>var activeEntityBase = FeatureGenerationContext.FindEntityBase(modelSymbol);</code></example>
    public static INamedTypeSymbol FindEntityBase(INamedTypeSymbol type)
    {
        for (var candidate = type.BaseType; candidate is not null; candidate = candidate.BaseType)
        {
            if (candidate.OriginalDefinition.ToDisplayString() == "BridgingIT.DevKit.Domain.ActiveEntity<TEntity, TId>")
            {
                return candidate;
            }
        }

        return null;
    }

    /// <summary>Formats the model's identifier type for use in generated context signatures.</summary>
    /// <example><code>var idTypeName = FeatureGenerationContext.GetIdTypeName(modelSymbol);</code></example>
    public static string GetIdTypeName(INamedTypeSymbol entity) =>
        FindEntityBase(entity)?.TypeArguments[1].ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) ?? "global::System.Guid";

    /// <summary>Resolves the ActiveEntity context type for a generated model.</summary>
    /// <example><code>var contextType = FeatureGenerationContext.GetContextType(compilation, entity);</code></example>
    public static INamedTypeSymbol GetContextType(Compilation compilation, INamedTypeSymbol entity) =>
        compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.ActiveEntityContext`2")
            ?.Construct(entity, FindEntityBase(entity).TypeArguments[1]);

    /// <summary>Formats a type with qualification and nullable annotations.</summary>
    /// <example><code>var parameterType = FeatureGenerationContext.GetTypeName(property.Type);</code></example>
    public static string GetTypeName(ITypeSymbol type) => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier));

    /// <summary>Returns the wrapped type of a nullable value type, or the original type.</summary>
    /// <example><code>var underlying = FeatureGenerationContext.UnwrapNullable(property.Type);</code></example>
    public static ITypeSymbol UnwrapNullable(ITypeSymbol type) =>
        type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable ? nullable.TypeArguments[0] : type;

    /// <summary>Reports a collision with a member reserved by the selected feature.</summary>
    /// <example><code>if (FeatureGenerationContext.HasCollision(output, modelSymbol, "Query")) return;</code></example>
    public static bool HasCollision(SourceProductionContext output, INamedTypeSymbol entity, string memberName)
    {
        if (entity.GetMembers(memberName).FirstOrDefault() is not { } member)
        {
            return false;
        }

        ReportCollision(output, member, memberName);
        return true;
    }

    /// <summary>Reports a member that conflicts with a generated non-generic method signature.</summary>
    /// <example><code>var conflict = FeatureGenerationContext.HasMethodCollision(output, entity, "Query", [], [contextType]);</code></example>
    public static bool HasMethodCollision(SourceProductionContext output, INamedTypeSymbol entity, string memberName, params ITypeSymbol[][] signatures)
    {
        var member = entity.GetMembers(memberName).FirstOrDefault(member => member is not IMethodSymbol method
            || (method.Arity == 0 && MatchesSignature(method.Parameters, signatures)));
        if (member is null)
        {
            return false;
        }

        ReportCollision(output, member, memberName);
        return true;
    }

    /// <summary>Records a generated member so later features can check its name and signatures.</summary>
    /// <param name="entity">The model receiving the member.</param>
    /// <param name="memberName">The emitted member name.</param>
    /// <param name="signatures">The by-value parameter types for each overload. Omit for a non-method member.</param>
    /// <example><code>context.ReserveGeneratedMember(entity, "Query", [], [contextType]);</code></example>
    public void ReserveGeneratedMember(INamedTypeSymbol entity, string memberName, params ITypeSymbol[][] signatures)
    {
        if (!this.generatedMembers.TryGetValue(entity, out var members))
        {
            members = new Dictionary<string, ITypeSymbol[][]>(StringComparer.Ordinal);
            this.generatedMembers.Add(entity, members);
        }

        members.Add(memberName, signatures);
    }

    /// <summary>Checks whether a proposed forwarder would overlap with a member emitted by another feature.</summary>
    /// <example><code>var collision = context.ConflictsWithGeneratedMember(entity, method.Name, method.Parameters.Skip(1));</code></example>
    public bool ConflictsWithGeneratedMember(INamedTypeSymbol entity, string memberName, IEnumerable<IParameterSymbol> parameters) =>
        this.generatedMembers.TryGetValue(entity, out var members)
        && members.TryGetValue(memberName, out var signatures)
        && (signatures.Length == 0 || MatchesSignature(parameters, signatures));

    private static bool MatchesSignature(IEnumerable<IParameterSymbol> parameters, ITypeSymbol[][] signatures)
    {
        var declared = parameters.ToArray();
        return signatures.Any(signature => declared.Length == signature.Length
            && declared.Zip(signature, (parameter, type) => parameter.RefKind == RefKind.None
                && SymbolEqualityComparer.Default.Equals(parameter.Type, type)).All(matches => matches));
    }

    /// <summary>Reports a generated signature collision at the conflicting source declaration.</summary>
    /// <example><code>FeatureGenerationContext.ReportCollision(output, member, member.Name);</code></example>
    public static void ReportCollision(SourceProductionContext output, ISymbol member, string name) =>
        ReportCollision(output, member.Locations.FirstOrDefault(), name);

    /// <summary>Reports a generated signature collision at the supplied source location.</summary>
    /// <example><code>FeatureGenerationContext.ReportCollision(output, location, "ForCustomer");</code></example>
    public static void ReportCollision(SourceProductionContext output, Location location, string name) =>
        output.ReportDiagnostic(Diagnostic.Create(MemberCollision, location, name));

    /// <summary>Reports an extension method that cannot be represented by a generated forwarder.</summary>
    /// <example><code>FeatureGenerationContext.ReportUnsupportedForwarder(output, method);</code></example>
    public static void ReportUnsupportedForwarder(SourceProductionContext output, IMethodSymbol method) =>
        output.ReportDiagnostic(Diagnostic.Create(UnsupportedForwarder, method.Locations.FirstOrDefault(), method.Name));

    /// <summary>Discovers source extension methods once for the current compilation.</summary>
    /// <example><code>var extensions = context.GetExtensions(compilation, cancellationToken);</code></example>
    public IEnumerable<IMethodSymbol> GetExtensions(Compilation compilation, System.Threading.CancellationToken cancellationToken) =>
        this.extensions ??= compilation.SyntaxTrees.SelectMany(tree =>
        {
            var model = compilation.GetSemanticModel(tree);
            return tree.GetRoot(cancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>()
                .Where(method => method.ParameterList.Parameters.FirstOrDefault()?.Modifiers.Any(SyntaxKind.ThisKeyword) == true)
                .Select(method => model.GetDeclaredSymbol(method, cancellationToken))
                .OfType<IMethodSymbol>()
                .Where(method => method.IsExtensionMethod);
        }).ToArray();

    /// <summary>Enumerates readable scalar properties on a model and its application base types.</summary>
    /// <example><code>var properties = context.GetQueryableProperties(modelSymbol);</code></example>
    public IEnumerable<IPropertySymbol> GetQueryableProperties(INamedTypeSymbol entity) =>
        GetModelProperties(entity).Where(property => property is { IsStatic: false, IsIndexer: false, GetMethod.DeclaredAccessibility: Accessibility.Public }
            && this.IsQueryable(UnwrapNullable(property.Type)));

    /// <summary>Enumerates model properties and the application base properties visible by name.</summary>
    /// <example><code>var properties = FeatureGenerationContext.GetModelProperties(modelSymbol);</code></example>
    public static IEnumerable<IPropertySymbol> GetModelProperties(INamedTypeSymbol entity)
    {
        var entityBase = FindEntityBase(entity);
        var names = new HashSet<string>();
        for (var type = entity; type is not null && !SymbolEqualityComparer.Default.Equals(type, entityBase); type = type.BaseType)
        {
            foreach (var member in type.GetMembers())
            {
                if (names.Add(member.Name) && member is IPropertySymbol property)
                {
                    yield return property;
                }
            }
        }
    }

    /// <summary>Enumerates readable scalar properties eligible for the requested generation feature.</summary>
    /// <param name="compilation">The compilation containing the ActiveEntity attribute declarations.</param>
    /// <param name="entity">The model receiving the generated members.</param>
    /// <param name="feature">The feature generating members from these properties.</param>
    /// <returns>The properties whose ignore flags do not include the feature.</returns>
    /// <example><code>var properties = context.GetQueryableProperties(compilation, entity, ActiveEntityFeatures.Specifications);</code></example>
    public IEnumerable<IPropertySymbol> GetQueryableProperties(Compilation compilation, INamedTypeSymbol entity, ActiveEntityFeatures feature)
        => this.GetQueryableProperties(entity).Where(p => !this.IsPropertyIgnored(compilation, p, feature));

    /// <summary>Checks whether a property or its base declaration excludes a generation feature.</summary>
    /// <example><code>var ignored = context.IsPropertyIgnored(compilation, property, ActiveEntityFeatures.ParentQueries);</code></example>
    public bool IsPropertyIgnored(Compilation compilation, IPropertySymbol property, ActiveEntityFeatures feature)
        => (this.ignoreAttribute ??= compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.ActiveEntityIgnoreAttribute")) is { } attributeType
            && IsIgnored(property, attributeType, feature);

    private static bool IsIgnored(IPropertySymbol property, INamedTypeSymbol attributeType, ActiveEntityFeatures feature)
    {
        for (var candidate = property; candidate is not null; candidate = candidate.OverriddenProperty)
        {
            var attribute = candidate.GetAttributes().FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, attributeType));
            if (attribute is not null)
            {
                var excluded = attribute.ConstructorArguments.FirstOrDefault().Value is int value
                    ? (ActiveEntityFeatures)value
                    : ActiveEntityFeatures.All;
                return (excluded & feature) != ActiveEntityFeatures.None;
            }
        }

        return false;
    }

    private bool IsQueryable(ITypeSymbol type)
    {
        // Roslyn does not expose a generated typed ID to another generator in the same run.
        if (type.TypeKind is TypeKind.Enum or TypeKind.Error
            || type.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_String
            || type.ToDisplayString() is "System.Guid" or "System.DateTime" or "System.DateTimeOffset"
                or "System.DateOnly" or "System.TimeOnly" or "System.TimeSpan")
        {
            return true;
        }

        for (var current = type.BaseType; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, this.ValueObjectSymbol)
                || SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, this.EnumerationSymbol))
            {
                return true;
            }
        }

        return false;
    }
}
#pragma warning restore RS2008
