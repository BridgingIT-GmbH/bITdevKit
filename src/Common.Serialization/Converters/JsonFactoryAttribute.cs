// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Reconstructs immutable JSON values through a static validating factory.</summary>
/// <param name="memberNames">The properties passed to the factory, or no names for an array-based factory.</param>
/// <remarks>
/// The public static factory returns the declared type or a Result of that type. Its parameter types
/// match the ordered property types. With no property names, it accepts one generic enumerable argument
/// and the declared type is enumerable. Derived classes inherit this contract.
/// Object writes retain ordinary serializable properties. Object reads use only factory arguments,
/// so computed metadata remains controlled by the factory.
/// A contract with one string property also supports dictionary keys using that property's scalar value.
/// </remarks>
/// <example><code>[JsonFactory(nameof(Value))] public sealed class ProductCode { /* Create(string value) */ }</code></example>
[AttributeUsage(AttributeTargets.Class, Inherited = true)]
public sealed class JsonFactoryAttribute(params string[] memberNames) : Attribute
{
    /// <summary>Gets the ordered property names supplied to the factory.</summary>
    /// <example><code>var names = attribute.MemberNames;</code></example>
    public IReadOnlyList<string> MemberNames { get; } = Array.AsReadOnly(memberNames);

    /// <summary>Gets or sets the static factory method name.</summary>
    /// <example><code>[JsonFactory(nameof(Value), MethodName = "From")]</code></example>
    public string MethodName { get; set; } = "Create";
}
