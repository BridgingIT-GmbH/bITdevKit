// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Collections;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;

/// <summary>Serializes factory-backed immutable objects, arrays, and string dictionary keys and validates them on reads.</summary>
/// <example><code>options.Converters.Add(new FactoryJsonConverterFactory());</code></example>
public sealed class FactoryJsonConverterFactory : JsonConverterFactory
{
    /// <summary>Checks for an inherited factory contract and a matching public static factory.</summary>
    /// <example><code>var supported = converter.CanConvert(typeof(ProductCode));</code></example>
    public override bool CanConvert(Type typeToConvert) =>
        !typeToConvert.IsAbstract && typeToConvert.IsClass &&
        typeToConvert.GetCustomAttribute<JsonConverterAttribute>(inherit: false) is null &&
        typeToConvert.GetCustomAttribute<JsonFactoryAttribute>(inherit: true) is { } contract &&
        FindFactory(typeToConvert, contract) is not null;

    /// <summary>Creates a converter for the declared object and its factory contract.</summary>
    /// <example><code>var converter = factory.CreateConverter(typeof(ProductCode), options);</code></example>
    public override JsonConverter CreateConverter(Type typeToConvert, JsonSerializerOptions options) =>
        (JsonConverter)Activator.CreateInstance(
            typeof(FactoryJsonConverter<>).MakeGenericType(typeToConvert),
            typeToConvert.GetCustomAttribute<JsonFactoryAttribute>(inherit: true), options);

    private static PropertyInfo[] GetMembers(Type type, JsonFactoryAttribute contract) =>
        contract.MemberNames.Select(name => type.GetProperty(name, BindingFlags.Public | BindingFlags.Instance)
            ?? throw new InvalidOperationException($"JSON factory member '{name}' was not found on '{type}'.")).ToArray();

    private static MethodInfo FindFactory(Type type, JsonFactoryAttribute contract)
    {
        var members = GetMembers(type, contract);
        return type.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.FlattenHierarchy)
            .SingleOrDefault(method => method.Name == contract.MethodName && !method.ContainsGenericParameters &&
                (method.ReturnType == type || method.ReturnType == typeof(Result<>).MakeGenericType(type)) &&
                (members.Length == 0
                    ? method.GetParameters() is [var parameter] &&
                        typeof(IEnumerable).IsAssignableFrom(parameter.ParameterType)
                    : method.GetParameters().Select(parameter => parameter.ParameterType)
                        .SequenceEqual(members.Select(member => member.PropertyType))));
    }

    private sealed class FactoryJsonConverter<T> : JsonConverter<T>
        where T : class
    {
        private readonly MethodInfo factory;
        private readonly JsonMember[] members;
        private readonly JsonMember[] serializedMembers;
        private readonly string[] jsonNames;
        private readonly StringComparer nameComparer;
        private readonly Type collectionType;
        private readonly Type itemType;
        private readonly JsonMember stringKeyMember;

        public FactoryJsonConverter(JsonFactoryAttribute contract, JsonSerializerOptions options)
        {
            this.factory = FindFactory(typeof(T), contract);
            this.nameComparer = options.PropertyNameCaseInsensitive ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
            if (contract.MemberNames.Count == 0)
            {
                this.collectionType = this.factory.GetParameters()[0].ParameterType;
                this.itemType = this.collectionType.GetInterfaces().Prepend(this.collectionType)
                    .First(type => type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>))
                    .GetGenericArguments()[0];
            }
            else
            {
                // Obtain ordinary object metadata without selecting this factory again.
                // Nested values still use the caller's converters when read or written.
                var metadataOptions = new JsonSerializerOptions(options);
                for (var index = metadataOptions.Converters.Count - 1; index >= 0; index--)
                {
                    if (metadataOptions.Converters[index] is FactoryJsonConverterFactory)
                    {
                        metadataOptions.Converters.RemoveAt(index);
                    }
                }

                var resolver = options.TypeInfoResolver ?? new DefaultJsonTypeInfoResolver();
                var properties = resolver.GetTypeInfo(typeof(T), metadataOptions).Properties;
                this.serializedMembers = properties.Select(property => new JsonMember(property, CreateMemberOptions(property, options))).ToArray();
                this.members = GetMembers(typeof(T), contract).Select(member =>
                    this.serializedMembers.Single(property => property.Property.AttributeProvider is MemberInfo info && info.Name == member.Name)).ToArray();
                this.jsonNames = this.members.Select(member => member.Property.Name).ToArray();
                if (this.members.Length == 1 && this.members[0].Property.PropertyType == typeof(string))
                {
                    this.stringKeyMember = this.members[0];
                }
            }
        }

        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            using var document = JsonDocument.ParseValue(ref reader);
            object[] arguments;
            if (this.collectionType is not null)
            {
                if (document.RootElement.ValueKind != JsonValueKind.Array)
                {
                    throw new JsonException($"Expected an array for {typeof(T).Name}.");
                }

                arguments = [document.RootElement.Deserialize(this.collectionType, options)];
            }
            else
            {
                arguments = this.ReadMembers(document.RootElement, options);
            }

            return this.CreateValue(arguments);
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (this.collectionType is not null)
            {
                writer.WriteStartArray();
                foreach (var item in (IEnumerable)value)
                {
                    JsonSerializer.Serialize(writer, item, this.itemType, options);
                }

                writer.WriteEndArray();
                return;
            }

            writer.WriteStartObject();
            foreach (var member in this.serializedMembers)
            {
                var property = member.Property;
                if (property.Get is null)
                {
                    continue;
                }

                var propertyValue = property.Get(value);
                var required = this.members.Contains(member);
                if (!required && (property.ShouldSerialize?.Invoke(value, propertyValue) == false ||
                    (property.ShouldSerialize is null && ShouldIgnore(property, propertyValue, options))))
                {
                    continue;
                }

                writer.WritePropertyName(property.Name);
                JsonSerializer.Serialize(writer, propertyValue, property.PropertyType, member.Options);
            }

            writer.WriteEndObject();
        }

        /// <summary>Validates a dictionary property name through a single-string factory contract.</summary>
        /// <example><code>var map = JsonSerializer.Deserialize&lt;Dictionary&lt;ProductCode, string&gt;&gt;(json, options);</code></example>
        public override T ReadAsPropertyName(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
            this.stringKeyMember is null
                ? base.ReadAsPropertyName(ref reader, typeToConvert, options)
                : this.CreateValue([reader.GetString()]);

        /// <summary>Writes the canonical string factory member as a dictionary property name.</summary>
        /// <example><code>var json = JsonSerializer.Serialize(new Dictionary&lt;ProductCode, string&gt; { [code] = "Item" }, options);</code></example>
        public override void WriteAsPropertyName(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
        {
            if (this.stringKeyMember is null)
            {
                base.WriteAsPropertyName(writer, value, options);
                return;
            }

            if (this.stringKeyMember.Property.Get?.Invoke(value) is not string key)
            {
                throw new JsonException($"The {typeof(T).Name} dictionary key must contain a non-null string.");
            }

            writer.WritePropertyName(key);
        }

        private T CreateValue(object[] arguments)
        {
            try
            {
                var created = this.factory.Invoke(null, arguments);
                if (created is Result<T> result)
                {
                    if (result.IsFailure)
                    {
                        throw new JsonException($"Invalid {typeof(T).Name}. {string.Join(" ", result.Messages)}");
                    }

                    created = result.Value;
                }

                return created as T ?? throw new JsonException($"The {typeof(T).Name} factory returned null.");
            }
            catch (TargetInvocationException exception) when (exception.InnerException is not null)
            {
                throw new JsonException($"Invalid {typeof(T).Name}. {exception.InnerException.Message}", exception.InnerException);
            }
        }

        private object[] ReadMembers(JsonElement element, JsonSerializerOptions options)
        {
            if (element.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException($"Expected an object for {typeof(T).Name}.");
            }

            var arguments = new object[this.members.Length];
            var supplied = new bool[this.members.Length];
            foreach (var property in element.EnumerateObject())
            {
                var index = Array.FindIndex(this.jsonNames, name => this.nameComparer.Equals(name, property.Name));
                if (index >= 0)
                {
                    var member = this.members[index];
                    arguments[index] = property.Value.Deserialize(member.Property.PropertyType, member.Options);
                    supplied[index] = true;
                }
                else if (options.UnmappedMemberHandling == JsonUnmappedMemberHandling.Disallow &&
                    !this.serializedMembers.Any(member => this.nameComparer.Equals(member.Property.Name, property.Name)))
                {
                    throw new JsonException($"Unknown member '{property.Name}' for {typeof(T).Name}.");
                }
            }

            for (var index = 0; index < supplied.Length; index++)
            {
                if (!supplied[index])
                {
                    throw new JsonException($"Missing member '{this.jsonNames[index]}' for {typeof(T).Name}.");
                }
            }

            return arguments;
        }

        private static bool ShouldIgnore(JsonPropertyInfo property, object value, JsonSerializerOptions options) =>
            options.IgnoreReadOnlyProperties && property.Set is null ||
            value is null && options.DefaultIgnoreCondition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault ||
            options.DefaultIgnoreCondition == JsonIgnoreCondition.WhenWritingDefault && property.PropertyType.IsValueType &&
                Equals(value, Activator.CreateInstance(property.PropertyType));

        private static JsonSerializerOptions CreateMemberOptions(JsonPropertyInfo property, JsonSerializerOptions options)
        {
            if (property.CustomConverter is null && property.NumberHandling is null)
            {
                return options;
            }

            var configured = new JsonSerializerOptions(options);
            if (property.CustomConverter is { } converter)
            {
                configured.Converters.Insert(0, converter);
            }

            if (property.NumberHandling is { } numberHandling)
            {
                configured.NumberHandling = numberHandling;
            }

            return configured;
        }

        private sealed record JsonMember(JsonPropertyInfo Property, JsonSerializerOptions Options);
    }
}
