// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Presentation.UnitTests.ModulesFixtures;

using BridgingIT.DevKit.Common;

/// <summary>Represents the first public read contract in the fixture assembly.</summary>
/// <example><code>ILookup contract = new FirstCandidate();</code></example>
public interface ILookup : IModuleContract;

/// <summary>Represents a second read interface implemented by the same service.</summary>
/// <example><code>IDetails contract = new FirstCandidate();</code></example>
public interface IDetails : IModuleContract;

/// <summary>Keeps an open generic interface in the assembly to verify discovery ignores it.</summary>
/// <example><code>var definition = typeof(IOpen&lt;&gt;);</code></example>
public interface IOpen<T> : IModuleContract;

/// <summary>Provides a nonpublishable base type that discovery must skip.</summary>
/// <example><code>AbstractChange change = new Changed();</code></example>
public abstract class AbstractChange : NotificationBase;

/// <summary>Identifies a published change with a registered subscriber.</summary>
/// <example><code>await notifier.PublishAsync(new Changed());</code></example>
public sealed class Changed : AbstractChange;

/// <summary>Represents a public notification without subscribers.</summary>
/// <example><code>await notifier.PublishAsync(new Deleted());</code></example>
public sealed class Deleted : AbstractChange;

/// <summary>Provides an implementation in the fixture assembly for ambiguity checks.</summary>
/// <example><code>ILookup lookup = new FirstCandidate();</code></example>
public sealed class FirstCandidate : ILookup, IDetails;

/// <summary>Makes the fixture assembly ambiguous when selected as the implementation source.</summary>
/// <example><code>ILookup lookup = new SecondCandidate();</code></example>
public sealed class SecondCandidate : ILookup, IDetails;
