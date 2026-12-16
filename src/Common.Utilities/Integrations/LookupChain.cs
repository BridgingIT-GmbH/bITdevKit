// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

/// <summary>Tracks references on the current asynchronous call path. Independent callers can still share in-flight work.</summary>
/// <example><code>using var entry = LookupChain.Enter("Certificates", name);</code></example>
public static class LookupChain
{
    private static readonly AsyncLocal<Frame> Current = new();

    /// <summary>Pushes one named lookup before checking shared work. Returns null when this would reenter the same lookup.</summary>
    /// <example><code>using var entry = LookupChain.Enter("Secrets", name); if (entry == null) return Result.Failure(LookupChain.Cycle());</code></example>
    public static IDisposable Enter(string feature, string name)
    {
        for (var frame = Current.Value; frame != null; frame = frame.Parent)
        {
            if (string.Equals(feature, frame.Feature, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(name, frame.Name, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }
        }

        return Current.Value = new Frame(feature, name, Current.Value);
    }

    /// <summary>Checks an explicit dependency graph without resolving live services or retaining the graph.</summary>
    /// <example><code>var result = LookupChain.ValidateReferences("HttpClients", name, ReferencesFor);</code></example>
    public static Result ValidateReferences(string feature, string name, Func<string, string, IEnumerable<(string Feature, string Name)>> references)
    {
        var complete = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return Visit(feature, name);

        Result Visit(string kind, string key)
        {
            var id = $"{kind.Length}/{kind}{key}";
            if (complete.Contains(id))
            {
                return Result.Success();
            }

            using var frame = Enter(kind, key);
            if (frame == null)
            {
                return Result.Failure(Cycle());
            }

            foreach (var target in references(kind, key))
            {
                var branch = Visit(target.Feature, target.Name);
                if (branch.IsFailure)
                {
                    return branch;
                }
            }

            complete.Add(id);
            return Result.Success();
        }
    }

    /// <summary>Identifies the features involved without emitting key names, registration names or provider data.</summary>
    /// <example><code>return Result.Failure(LookupChain.Cycle());</code></example>
    public static IntegrationError Cycle()
    {
        var path = new Stack<string>();
        for (var frame = Current.Value; frame != null && path.Count < 8; frame = frame.Parent)
        {
            path.Push(frame.Feature switch
            {
                "Secrets" or "Certificates" or "AccessTokens" or "HttpClients" => frame.Feature,
                _ => "Integration"
            });
        }

        return new("CircularDependency", $"Circular integration dependency ({string.Join(" -> ", path)}).");
    }

    private sealed record Frame(string Feature, string Name, Frame Parent) : IDisposable
    {
        public void Dispose()
        {
            if (ReferenceEquals(Current.Value, this))
            {
                Current.Value = this.Parent;
            }
        }
    }
}
