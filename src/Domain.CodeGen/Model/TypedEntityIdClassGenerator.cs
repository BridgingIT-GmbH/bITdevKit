// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

/// <summary>
///     A source generator that generates strongly-typed entity ID classes based on a specified attribute.
///     Uses the DevKit TypedEntityId attribute to generate an ID and its JSON converter.
/// </summary>
/// <example><code>[TypedEntityId&lt;Guid&gt;] public class Ticket : Entity&lt;TicketId&gt; { }</code></example>
#pragma warning disable RS1035 // Do not use APIs banned for analyzers
#pragma warning disable RS1036 // Specify analyzer banned API enforcement setting
#pragma warning disable RS1042 // Implementations of this interface are not allowed
#pragma warning disable RS1038 // Compiler extensions should be implemented in assemblies with compiler-provided references
#pragma warning disable RS2008 // Generator diagnostics ship with the DevKit package
[Generator]
public class TypedEntityIdClassGenerator : ISourceGenerator
{
    private static readonly DiagnosticDescriptor InvalidBacking = new("BDKID001", "Unsupported typed ID backing",
        "'{0}' is not a supported typed ID backing. Use Guid, int, long, or string.",
        "TypedEntityId", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor InvalidTarget = new("BDKID002", "Unsupported typed ID target",
        "'{0}' must be a non-generic class. An annotated ID declaration must also be top-level and partial.",
        "TypedEntityId", DiagnosticSeverity.Error, isEnabledByDefault: true);

    private static readonly DiagnosticDescriptor DuplicateId = new("BDKID003", "Generated typed ID collision",
        "The annotated class would generate an ID that is already generated as '{0}'",
        "TypedEntityId", DiagnosticSeverity.Error, isEnabledByDefault: true);

    /// <summary>
    ///     Executes the source generation process for generating strongly-typed entity ID classes
    ///     based on specified attributes.
    /// </summary>
    /// <param name="context">
    ///     The context provided by the Roslyn compilation process, which contains
    ///     information about the source code being compiled.
    /// </param>
    public void Execute(GeneratorExecutionContext context)
    {
        var compilation = context.Compilation;

        var attributeType = compilation.GetTypeByMetadataName("BridgingIT.DevKit.Domain.Model.TypedEntityIdAttribute`1");
        if (attributeType is null)
        {
            return;
        }

        var classesWithAttribute = compilation.SyntaxTrees.SelectMany(tree => tree.GetRoot(context.CancellationToken).DescendantNodes())
            .OfType<TypeDeclarationSyntax>()
            .Where(declaration => declaration.AttributeLists.Count > 0);

        var generated = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var hintNames = new HashSet<string>();
        foreach (var classDeclaration in classesWithAttribute)
        {
            var semanticModel = compilation.GetSemanticModel(classDeclaration.SyntaxTree);
            var classSymbol = semanticModel.GetDeclaredSymbol(classDeclaration, context.CancellationToken);
            if (classSymbol != null && generated.Add(classSymbol))
            {
                var attribute = classSymbol.GetAttributes()
                    .FirstOrDefault(attribute => SymbolEqualityComparer.Default.Equals(attribute.AttributeClass?.OriginalDefinition, attributeType));
                if (attribute != null)
                {
                    var underlyingType = attribute.AttributeClass.TypeArguments.First();
                    var location = attribute.ApplicationSyntaxReference?.GetSyntax(context.CancellationToken).GetLocation() ?? classDeclaration.Identifier.GetLocation();
                    if (underlyingType.SpecialType is not (SpecialType.System_Int32 or SpecialType.System_Int64 or SpecialType.System_String)
                        && underlyingType.ToDisplayString() != "System.Guid")
                    {
                        context.ReportDiagnostic(Diagnostic.Create(InvalidBacking, location, underlyingType.ToDisplayString()));
                        continue;
                    }

                    var isId = classSymbol.Name.EndsWith("Id", StringComparison.Ordinal);
                    if (classDeclaration is not ClassDeclarationSyntax || classSymbol.IsGenericType
                        || classDeclaration.Modifiers.Any(SyntaxKind.FileKeyword)
                        || (isId && (classSymbol.ContainingType is not null || !classDeclaration.Modifiers.Any(SyntaxKind.PartialKeyword))))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(InvalidTarget, location, classSymbol.Name));
                        continue;
                    }

                    var fileName = $"{GetGeneratedIdName(classSymbol.Name)}.g.cs";
                    var hintName = classSymbol.ContainingNamespace.IsGlobalNamespace
                        ? fileName
                        : $"{classSymbol.ContainingNamespace.ToDisplayString()}.{fileName}";
                    if (!hintNames.Add(hintName))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(DuplicateId, location, hintName));
                        continue;
                    }

                    context.AddSource(hintName, SourceText.From(GenerateIdClassCode(classSymbol, underlyingType), Encoding.UTF8));
                }
            }
        }
    }

    /// <summary>
    /// Executes the initialize operation.
    /// </summary>
    /// <param name="context">The context for the operation.</param>
    public void Initialize(GeneratorInitializationContext context)
    {
        // No initialization required
    }

    /// <summary>Gets the typed ID class name generated for an annotated model.</summary>
    /// <example><code>var name = TypedEntityIdClassGenerator.GetGeneratedIdName("Customer");</code></example>
    public static string GetGeneratedIdName(string modelName) =>
        modelName.EndsWith("Id", StringComparison.Ordinal) ? modelName : $"{modelName}Id";

    private static string GenerateIdClassCode(INamedTypeSymbol entityType, ITypeSymbol underlyingType)
    {
        var className = GetGeneratedIdName(entityType.Name);
        var namespaceDeclaration = entityType.ContainingNamespace.IsGlobalNamespace
            ? string.Empty
            : $"namespace {entityType.ContainingNamespace.ToDisplayString()};";
        var typeName = underlyingType.Name;

        var createMethod = GetCreateMethod(underlyingType, className);
        var parseMethod = GetParseMethod(underlyingType, className);
        var converterClass = GenerateJsonConverterClass(className, underlyingType);
        var isString = underlyingType.SpecialType == SpecialType.System_String;
        var stringConversions = isString ? string.Empty : $@"
        public static implicit operator string({className} id) => id?.Value.ToString();
        public static implicit operator {className}(string id) => Create(id);";
        var primitiveFactory = isString ? string.Empty : $@"
        public static {className} Create({typeName} id)
        {{
            return new {className}(id);
        }}";

        return $@"
// <auto-generated />
{namespaceDeclaration}
    using System;
    using System.Collections.Generic;
    using System.Diagnostics;
    using System.Text.Json;
    using System.Text.Json.Serialization;
    using BridgingIT.DevKit.Domain.Model;

    [DebuggerDisplay(""{{Value}}"")]
    [JsonConverter(typeof({className}JsonConverter))]
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public partial class {className} : EntityId<{typeName}>
    {{
        protected {className}()
        {{
        }}

        protected {className}({typeName} value)
        {{
            this.Value = value;
        }}

        public override {typeName} Value {{ get; protected set; }}

        public bool IsEmpty => this.Value{GetIsEmptyCheck(underlyingType)};

        public static implicit operator {typeName}({className} id) => id?.Value ?? default;
        public static implicit operator {className}({typeName} id) => Create(id);
        {stringConversions}

        {createMethod}
        {primitiveFactory}

        {parseMethod}

        protected override IEnumerable<object> GetAtomicValues()
        {{
            yield return this.Value;
        }}
    }}

    {converterClass}
";
    }

    private static string GetCreateMethod(ITypeSymbol underlyingType, string className)
    {
        if (underlyingType.ToString() == "System.Guid")
        {
            return $@"public static {className} Create()
        {{
            return new {className}(Guid.NewGuid());
        }}";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int32 ||
            underlyingType.SpecialType == SpecialType.System_Int64)
        {
            return $@"// Note: Implement a strategy for generating new IDs for integer/long
        public static {className} Create()
        {{
            //Implement a strategy for generating new integer IDs
            throw new NotImplementedException();
        }}";
        }

        return $@"// Note: Implement a strategy for generating new IDs for this type
        public static {className} Create()
        {{
            //Implement a strategy for generating new IDs
            throw new NotImplementedException();
        }}";
    }

    private static string GetParseMethod(ITypeSymbol underlyingType, string className)
    {
        if (underlyingType.ToString() == "System.Guid")
        {
            return $@"public static {className} Create(string id)
        {{
            if (string.IsNullOrEmpty(id))
            {{
                throw new ArgumentException(""Id cannot be null or empty."", nameof(id));
            }}

            return new {className}(Guid.Parse(id));
        }}";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int32)
        {
            return $@"public static {className} Create(string id)
        {{
            if (string.IsNullOrEmpty(id))
            {{
                throw new ArgumentException(""Id cannot be null or empty."", nameof(id));
            }}

            return new {className}(int.Parse(id));
        }}";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int64)
        {
            return $@"public static {className} Create(string id)
        {{
            if (string.IsNullOrEmpty(id))
            {{
                throw new ArgumentException(""Id cannot be null or empty."", nameof(id));
            }}

            return new {className}(long.Parse(id));
        }}";
        }

        if (underlyingType.SpecialType == SpecialType.System_String)
        {
            return $@"public static {className} Create(string id)
        {{
            if (string.IsNullOrEmpty(id))
            {{
                throw new ArgumentException(""Id cannot be null or empty."", nameof(id));
            }}

            return new {className}(id);
        }}";
        }

        return $@"// Note: Implement a custom parsing strategy for this type
        public static {className} Create(string id)
        {{
            throw new NotImplementedException(""Implement a custom parsing strategy for this type"");
        }}";
    }

    private static string GetIsEmptyCheck(ITypeSymbol underlyingType)
    {
        if (underlyingType.ToString() == "System.Guid")
        {
            return " == Guid.Empty";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int32 ||
            underlyingType.SpecialType == SpecialType.System_Int64)
        {
            return " == 0";
        }

        if (underlyingType.SpecialType == SpecialType.System_String)
        {
            return " == null || this.Value == string.Empty";
        }

        return "; // Implement custom empty check for this type";
    }

    private static string GenerateJsonConverterClass(string className, ITypeSymbol underlyingType)
    {
        var readMethod = GetJsonConverterReadMethod(underlyingType, className);
        var writeMethod = GetJsonConverterWriteMethod(underlyingType);

        return $@"
    [System.Diagnostics.CodeAnalysis.ExcludeFromCodeCoverage]
    public class {className}JsonConverter : JsonConverter<{className}>
    {{
        public override {className} Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {{
            {readMethod}
        }}

        public override void Write(Utf8JsonWriter writer, {className} value, JsonSerializerOptions options)
        {{
            {writeMethod}
        }}
    }}";
    }

    private static string GetJsonConverterReadMethod(ITypeSymbol underlyingType, string className)
    {
        if (underlyingType.ToString() == "System.Guid")
        {
            return $@"if (reader.TokenType == JsonTokenType.Null)
                return null;

            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException(""Expected string value for {className}"");

            var guidString = reader.GetString();
            return {className}.Create(guidString);";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int32)
        {
            return $@"if (reader.TokenType == JsonTokenType.Null)
                return null;

            if (reader.TokenType != JsonTokenType.Number)
                throw new JsonException(""Expected number value for {className}"");

            var intValue = reader.GetInt32();
            return {className}.Create(intValue);";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int64)
        {
            return $@"if (reader.TokenType == JsonTokenType.Null)
                return null;

            if (reader.TokenType != JsonTokenType.Number)
                throw new JsonException(""Expected number value for {className}"");

            var longValue = reader.GetInt64();
            return {className}.Create(longValue);";
        }

        if (underlyingType.SpecialType == SpecialType.System_String)
        {
            return $@"if (reader.TokenType == JsonTokenType.Null)
                return null;

            if (reader.TokenType != JsonTokenType.String)
                throw new JsonException(""Expected string value for {className}"");

            var stringValue = reader.GetString();
            return {className}.Create(stringValue);";
        }

        return $@"throw new JsonException(""Unsupported type for {className}"");";
    }

    private static string GetJsonConverterWriteMethod(ITypeSymbol underlyingType)
    {
        if (underlyingType.ToString() == "System.Guid")
        {
            return @"
            if (value == null)
                writer.WriteNullValue();
            else
                writer.WriteStringValue(value.Value.ToString());";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int32)
        {
            return @"
            if (value == null)
                writer.WriteNullValue();
            else
                writer.WriteNumberValue(value.Value);";
        }

        if (underlyingType.SpecialType == SpecialType.System_Int64)
        {
            return @"
            if (value == null)
                writer.WriteNullValue();
            else
                writer.WriteNumberValue(value.Value);";
        }

        if (underlyingType.SpecialType == SpecialType.System_String)
        {
            return @"
            if (value == null)
                writer.WriteNullValue();
            else
                writer.WriteStringValue(value.Value);";
        }

        return @"throw new JsonException(""Unsupported type for writing"");";
    }
}
#pragma warning restore RS1042 // Implementations of this interface are not allowed
#pragma warning restore RS1036 // Specify analyzer banned API enforcement setting
#pragma warning restore RS1035 // Do not use APIs banned for analyzers
#pragma warning restore RS1038 // Compiler extensions should be implemented in assemblies with compiler-provided references
