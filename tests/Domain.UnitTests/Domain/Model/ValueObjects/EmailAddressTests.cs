// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Domain.UnitTests.Domain.Model;

using System.Text;
using System.Text.Json;
using BridgingIT.DevKit.Domain.Model;

/// <summary>Checks mailbox validation, normalization, equality, and factory-backed JSON reconstruction.</summary>
/// <example><code>dotnet test --filter FullyQualifiedName~EmailAddressTests</code></example>
[UnitTest("Domain")]
public class EmailAddressTests
{
    /// <summary>Accepts a single mailbox and normalizes only its domain and surrounding whitespace.</summary>
    /// <example><code>var email = EmailAddress.Create(" Buyer@EXAMPLE.COM ");</code></example>
    [Theory]
    [InlineData(" Buyer@EXAMPLE.COM ", "Buyer@example.com")]
    [InlineData("buyer+orders@example.com", "buyer+orders@example.com")]
    [InlineData("first.last@example.co.uk", "first.last@example.co.uk")]
    [InlineData("o'brien@example.com", "o'brien@example.com")]
    [InlineData("Buyer@BÜCHER.example", "Buyer@xn--bcher-kva.example")]
    [InlineData("Buyer@XN--BCHER-KVA.EXAMPLE", "Buyer@xn--bcher-kva.example")]
    [InlineData("Jöhn@example.com", "Jöhn@example.com")]
    [InlineData("\"quoted user\"@EXAMPLE.COM", "\"quoted user\"@example.com")]
    [InlineData("\"buyer@orders\"@EXAMPLE.COM", "\"buyer@orders\"@example.com")]
    [InlineData("postmaster@localhost", "postmaster@localhost")]
    [InlineData("buyer@[127.0.0.1]", "buyer@[127.0.0.1]")]
    [InlineData("buyer@[IPv6:2001:DB8::1]", "buyer@[IPv6:2001:db8::1]")]
    public void Create_ValidMailbox_ReturnsNormalizedValue(string input, string expected)
    {
        var sut = EmailAddress.Create(input);

        sut.IsSuccess.ShouldBeTrue();
        sut.Value.Value.ShouldBe(expected);
        sut.Value.ToString().ShouldBe(expected);
        EmailAddress.Create(sut.Value.Value).Value.ShouldBe(sut.Value);
    }

    /// <summary>Rejects malformed addresses, header forms, lists, and control characters without throwing.</summary>
    /// <example><code>EmailAddress.Create("Buyer &lt;buyer@example.com&gt;").IsFailure</code></example>
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("buyer")]
    [InlineData("@example.com")]
    [InlineData("buyer@")]
    [InlineData("buyer@@example.com")]
    [InlineData("buyer..orders@example.com")]
    [InlineData(".buyer@example.com")]
    [InlineData("buyer.@example.com")]
    [InlineData("buyer@bad_domain.example")]
    [InlineData("buyer@-example.com")]
    [InlineData("buyer@example-.com")]
    [InlineData("buyer@example..com")]
    [InlineData("buyer@example.com.")]
    [InlineData("buyer@[not-an-address]")]
    [InlineData("buyer@[999.1.1.1]")]
    [InlineData("Buyer <buyer@example.com>")]
    [InlineData("<buyer@example.com>")]
    [InlineData("buyer(comment)@example.com")]
    [InlineData("buyer@example.com (comment)")]
    [InlineData("buyer@example.com,other@example.com")]
    [InlineData("buyer@example.com;other@example.com")]
    [InlineData("buy er@example.com")]
    [InlineData("buyer@example.com\r\nBcc: other@example.com")]
    [InlineData("buyer@example.com\r\n")]
    [InlineData("buyer\t@example.com")]
    [InlineData("buyer\0@example.com")]
    public void Create_InvalidMailbox_ReturnsFailure(string input)
    {
        var sut = EmailAddress.Create(input);

        sut.IsFailure.ShouldBeTrue();
        sut.Messages.ShouldNotBeEmpty();
    }

    /// <summary>Applies SMTP byte limits to the local part and complete normalized address.</summary>
    /// <example><code>var maximum = EmailAddress.MaxLength;</code></example>
    [Fact]
    public void Create_LengthBoundaries_UsesUtf8Bytes()
    {
        var local = new string('a', 64);
        var domain = $"{new string('b', 63)}.{new string('c', 63)}.{new string('d', 61)}";
        var maximum = $"{local}@{domain}";

        EmailAddress.Create(maximum).IsSuccess.ShouldBeTrue();
        Encoding.UTF8.GetByteCount(maximum).ShouldBe(EmailAddress.MaxLength);
        EmailAddress.Create($"{local}@{domain}d").IsFailure.ShouldBeTrue();
        EmailAddress.Create($"{local}a@example.com").IsFailure.ShouldBeTrue();
        EmailAddress.Create($"{new string('é', 32)}@example.com").IsSuccess.ShouldBeTrue();
        EmailAddress.Create($"{new string('é', 33)}@example.com").IsFailure.ShouldBeTrue();
    }

    /// <summary>Applies the overall byte limit after internationalized domains have been encoded.</summary>
    /// <example><code>var email = EmailAddress.Create("Buyer@bücher.example");</code></example>
    [Fact]
    public void Create_InternationalizedLengthBoundary_UsesNormalizedDomain()
    {
        var local = new string('a', 64);
        var domain = $"bücher.{new string('b', 63)}.{new string('c', 63)}.{new string('d', 47)}";

        var sut = EmailAddress.Create($"{local}@{domain}");

        sut.IsSuccess.ShouldBeTrue();
        Encoding.UTF8.GetByteCount(sut.Value.Value).ShouldBe(EmailAddress.MaxLength);
        EmailAddress.Create($"{local}@{domain}d").IsFailure.ShouldBeTrue();
        EmailAddress.Create($"buyer@{new string('a', 64)}.example").IsFailure.ShouldBeTrue();
    }

    /// <summary>Collapses domain spelling variants while keeping distinct local parts and tags distinct.</summary>
    /// <example><code>var distinct = addresses.ToHashSet();</code></example>
    [Fact]
    public void Equality_NormalizedValues_PreservesMailboxIdentity()
    {
        var sut = EmailAddress.Create("Buyer@BÜCHER.EXAMPLE").Value;
        var same = EmailAddress.Create("Buyer@xn--bcher-kva.example").Value;
        var differentCase = EmailAddress.Create("buyer@bücher.example").Value;
        var tagged = EmailAddress.Create("Buyer+orders@bücher.example").Value;

        sut.ShouldBe(same);
        sut.Equals((object)same).ShouldBeTrue();
        ((ValueObject)sut == same).ShouldBeTrue();
        sut.GetHashCode().ShouldBe(same.GetHashCode());
        sut.ShouldNotBe(differentCase);
        sut.ShouldNotBe(tagged);
        new HashSet<EmailAddress> { sut, same, differentCase, tagged }.Count.ShouldBe(3);
    }

    /// <summary>Restores scalar object JSON through the factory with DevKit or explicitly registered options.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;EmailAddress&gt;(json, options);</code></example>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RoundTrip_Json_PreservesValueAndNormalizesInput(bool useDefaults)
    {
        var options = useDefaults ? DefaultJsonSerializerOptions.Create() : new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new FactoryJsonConverterFactory() }
        };
        var sut = EmailAddress.Create("Buyer@BÜCHER.EXAMPLE").Value;

        var json = JsonSerializer.SerializeToElement(sut, options);
        var restored = json.Deserialize<EmailAddress>(options);

        json.EnumerateObject().ShouldHaveSingleItem().Name.ShouldBe("value");
        restored.ShouldBe(sut);
        JsonSerializer.Deserialize<EmailAddress>("{\"value\":\" Buyer@EXAMPLE.COM \"}", options).Value.ShouldBe("Buyer@example.com");
        JsonSerializer.Deserialize<EmailAddress>("null", options).ShouldBeNull();
    }

    /// <summary>Rejects incomplete or invalid object JSON through the same factory validation.</summary>
    /// <example><code>JsonSerializer.Deserialize&lt;EmailAddress&gt;("{\"value\":\"invalid\"}", options);</code></example>
    [Theory]
    [InlineData("{}")]
    [InlineData("{\"value\":null}")]
    [InlineData("{\"value\":\"\"}")]
    [InlineData("{\"value\":\"invalid\"}")]
    [InlineData("{\"value\":\"Buyer <buyer@example.com>\"}")]
    [InlineData("{\"value\":42}")]
    [InlineData("[]")]
    [InlineData("\"buyer@example.com\"")]
    public void Deserialize_InvalidJson_ThrowsJsonException(string json)
    {
        var sut = DefaultJsonSerializerOptions.Create();

        Should.Throw<JsonException>(() => JsonSerializer.Deserialize<EmailAddress>(json, sut));
    }

    /// <summary>Restores nested addresses and null collection positions through both stream overloads.</summary>
    /// <example><code>var restored = serializer.Deserialize&lt;MailboxEnvelope&gt;(stream);</code></example>
    [Fact]
    public void RoundTrip_StreamModel_PreservesAddressesAndNullPositions()
    {
        ISerializer sut = new SystemTextJsonSerializer();
        var address = EmailAddress.Create("Buyer@EXAMPLE.COM").Value;
        var model = new MailboxEnvelope(address, [null, address]);
        using var stream = new MemoryStream();

        sut.Serialize(model, stream);
        var generic = sut.Deserialize<MailboxEnvelope>(stream);
        var runtime = (MailboxEnvelope)sut.Deserialize(stream, typeof(MailboxEnvelope));

        foreach (var restored in new[] { generic, runtime })
        {
            restored.To.ShouldBe(address);
            restored.Cc.ShouldBe(model.Cc);
        }
    }

    /// <summary>Combines mailbox addresses with optional collection entries.</summary>
    /// <example><code>var envelope = new MailboxEnvelope(address, [null, address]);</code></example>
    public sealed record MailboxEnvelope(EmailAddress To, IReadOnlyList<EmailAddress> Cc);
}
