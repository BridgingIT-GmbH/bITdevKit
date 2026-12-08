// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved
// Use of this source code is governed by an MIT-style license that can be
// found in the LICENSE file at https://github.com/bridgingit/bitdevkit/license

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

/// <summary>Verifies that annotated DevKit models compile with their generated entity IDs.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~TypedEntityIdClassGeneratorTests</code></example>
[UnitTest("Domain")]
public class TypedEntityIdClassGeneratorTests
{
    /// <summary>Verifies the factories and conversions for a generated GUID ID.</summary>
    /// <example><code>[TypedEntityId&lt;Guid&gt;] public class User : Entity&lt;UserId&gt; { }</code></example>
    [Fact]
    public void GenerateIdClass_ForValidEntityWithGuid_ShouldGenerateCorrectCode()
    {
        // Arrange
        const string source = """
            using System;
            using BridgingIT.DevKit.Domain.Model;

            [TypedEntityId<Guid>]
            public class User : Entity<UserId>
            {
                public string Name { get; set; }
            }
            """;

        // Act
        var generatedCode = CompileAndGetGeneratedCode(source);

        // Assert
        Assert.Contains("public partial class UserId : EntityId<Guid>", generatedCode);
        Assert.Contains("public static UserId Create()", generatedCode);
        Assert.Contains("public static UserId Create(Guid id)", generatedCode);
        Assert.Contains("public static UserId Create(string id)", generatedCode);
        Assert.Contains("public static implicit operator Guid(UserId id) => id?.Value ?? default;", generatedCode);
        Assert.Contains("public static implicit operator string(UserId id) => id?.Value.ToString();", generatedCode);
        Assert.Contains("public static implicit operator UserId(Guid id) => Create(id);", generatedCode);
    }

    /// <summary>Verifies the factories and conversions for a generated integer ID.</summary>
    /// <example><code>[TypedEntityId&lt;int&gt;] public class Order : Entity&lt;OrderId&gt; { }</code></example>
    [Fact]
    public void GenerateIdClass_ForValidEntityWithInt_ShouldGenerateCorrectCode()
    {
        // Arrange
        const string source = """
            using BridgingIT.DevKit.Domain.Model;

            [TypedEntityId<int>]
            public class Order : Entity<OrderId>
            {
                public decimal Amount { get; set; }
            }
            """;

        // Act
        var generatedCode = CompileAndGetGeneratedCode(source);

        // Assert
        Assert.Contains("public partial class OrderId : EntityId<Int32>", generatedCode);
        Assert.Contains("public static OrderId Create(Int32 id)", generatedCode);
        Assert.Contains("public static OrderId Create(string id)", generatedCode);
        Assert.Contains("public static implicit operator Int32(OrderId id) => id?.Value ?? default;", generatedCode);
        Assert.Contains("public static implicit operator string(OrderId id) => id?.Value.ToString();", generatedCode);
        Assert.Contains("public static implicit operator OrderId(Int32 id) => Create(id);", generatedCode);
    }

    /// <summary>Verifies that the generator can extend a partial ID declaration.</summary>
    /// <example><code>[TypedEntityId&lt;Guid&gt;] public partial class ProductId { }</code></example>
    [Fact]
    public void GenerateIdClass_ForNonEntityClass_ShouldGenerateId()
    {
        // Arrange
        const string source = """
            using System;
            using BridgingIT.DevKit.Domain.Model;

            [TypedEntityId<Guid>]
            public partial class ProductId
            {
            }
            """;

        // Act
        var generatedCode = CompileAndGetGeneratedCode(source);

        // Assert
        Assert.Contains("public partial class ProductId : EntityId<Guid>", generatedCode);
    }

    /// <summary>Verifies ID generation for a model that inherits through a DevKit entity base class.</summary>
    /// <example><code>[TypedEntityId&lt;Guid&gt;] public class Product : BaseEntity { }</code></example>
    [Fact]
    public void GenerateIdClass_ForIndirectEntityImplementation_ShouldGenerateCorrectCode()
    {
        // Arrange
        const string source = """
            using System;
            using BridgingIT.DevKit.Domain.Model;

            public abstract class BaseEntity : Entity<ProductId> { }

            [TypedEntityId<Guid>]
            public class Product : BaseEntity
            {
                public string Name { get; set; }
            }
            """;

        // Act
        var generatedCode = CompileAndGetGeneratedCode(source);

        // Assert
        Assert.Contains("public partial class ProductId : EntityId<Guid>", generatedCode);
        Assert.Contains("public static ProductId Create()", generatedCode);
        Assert.Contains("public static ProductId Create(Guid id)", generatedCode);
        Assert.Contains("public static ProductId Create(string id)", generatedCode);
    }

    private static string CompileAndGetGeneratedCode(string source)
    {
        var trustedAssemblies = (string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES");
        var references = trustedAssemblies.Split(Path.PathSeparator).Distinct()
            .Select(path => MetadataReference.CreateFromFile(path));
        var input = CSharpCompilation.Create("TypedEntityIdConsumer", [CSharpSyntaxTree.ParseText(source)], references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

        var driver = CSharpGeneratorDriver.Create(new TypedEntityIdClassGenerator())
            .RunGeneratorsAndUpdateCompilation(input, out var output, out var diagnostics);

        using var assembly = new MemoryStream();
        var result = output.Emit(assembly);
        var errors = diagnostics.Concat(result.Diagnostics).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.Empty(errors);

        var generatorResult = Assert.Single(driver.GetRunResult().Results);
        return Assert.Single(generatorResult.GeneratedSources).SourceText.ToString();
    }
}
