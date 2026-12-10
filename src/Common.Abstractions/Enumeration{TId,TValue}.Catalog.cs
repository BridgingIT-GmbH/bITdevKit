// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;

public abstract partial class Enumeration<TId, TValue>
{
    private static readonly ConditionalWeakTable<Type, IdentifierRevision> IdentifierRevisions = new();

    private sealed class IdentifierRevision
    {
        public long Value;
    }

    // Wrapping IDs allows the same dictionary and equality rules to accept null IDs.
    private readonly record struct Identifier(TId Value);

    private static class Catalog<TEnumeration>
        where TEnumeration : IEnumeration<TId, TValue>
    {
        private static readonly FieldInfo[] Fields = typeof(TEnumeration)
            .GetFields(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly)
            .Where(field => !field.IsLiteral &&
                (field.FieldType.IsInterface || field.FieldType.IsAssignableFrom(typeof(TEnumeration)) ||
                    typeof(TEnumeration).IsAssignableFrom(Nullable.GetUnderlyingType(field.FieldType)) ||
                    typeof(TEnumeration).IsAssignableFrom(field.FieldType) ||
                    (typeof(TEnumeration).IsInterface && !field.FieldType.IsSealed)))
            .ToArray();

        // An explicit type initializer can reenter lookup before its final assignment to
        // a readonly field. Keep its discovery live even when every field is already assigned.
        private static readonly bool CanCache = !typeof(TEnumeration).IsValueType && HasImmutableIdentifier() &&
            (typeof(TEnumeration).Attributes & TypeAttributes.BeforeFieldInit) != 0;
        private static readonly int[] WritableFields = Enumerable.Range(0, Fields.Length)
            .Where(index => !Fields[index].IsInitOnly)
            .ToArray();
        private static readonly IdentifierRevision TrackedRevision = GetTrackedIdentifierRevision();
        private static readonly Func<TEnumeration[], bool> FieldsMatch = CreateFieldCheck();
        private static Snapshot cached;

        public static Snapshot Get()
        {
            var revision = ReadRevision();
            var current = Volatile.Read(ref cached);
            if (current is not null && FieldsMatch(current.Members) &&
                (TrackedRevision is null ? IdsMatch(current) : current.Revision == revision))
            {
                return current;
            }

            var replacement = ReadFields(revision);
            // Ignore holes when reading, but do not cache them. A type initializer can call lookup
            // before it finishes assigning its members.
            if (CanCache && replacement.Members.Length == Fields.Length && revision == ReadRevision() &&
                TracksAllMemberIds(replacement))
            {
                Volatile.Write(ref cached, replacement);
            }

            return replacement;
        }

        private static long ReadRevision() => TrackedRevision is null ? 0 : Volatile.Read(ref TrackedRevision.Value);

        private static IdentifierRevision GetTrackedIdentifierRevision()
        {
            var type = typeof(TEnumeration);
            var enumeration = typeof(Enumeration<TId, TValue>);
            var contract = typeof(IEnumeration<TId, TValue>);
            if (!CanCache || !enumeration.IsAssignableFrom(type) ||
                !type.GetInterfaces().Contains(contract))
            {
                return null;
            }

            // Only the base ID setter signals changes. Interface implementations that supply a
            // different getter still compare live IDs before using the index.
            var mapping = type.GetInterfaceMap(contract);
            var getter = Array.IndexOf(mapping.InterfaceMethods, contract.GetProperty(nameof(Id)).GetMethod);
            return mapping.TargetMethods[getter].DeclaringType == enumeration
                ? IdentifierRevisions.GetValue(type, _ => new IdentifierRevision())
                : null;
        }

        private static bool TracksAllMemberIds(Snapshot snapshot) =>
            TrackedRevision is null || typeof(TEnumeration).IsSealed ||
            snapshot.Members.All(member => member.GetType() == typeof(TEnumeration));

        private static Snapshot ReadFields(long revision)
        {
            var members = new List<TEnumeration>(Fields.Length);
            var ids = TrackedRevision is null ? new List<TId>(Fields.Length) : null;
            var byId = new Dictionary<Identifier, Entry>(Fields.Length);

            foreach (var field in Fields)
            {
                if (field.GetValue(null) is not TEnumeration member)
                {
                    continue;
                }

                var id = member.Id;
                var key = new Identifier(id);
                if (byId.TryGetValue(key, out var existing))
                {
                    if (!ReferenceEquals(existing.Member, member))
                    {
                        throw new InvalidOperationException(
                            $"Enumeration '{typeof(TEnumeration)}' declares ID '{(object)id ?? "<null>"}' in both '{existing.Field.Name}' and '{field.Name}'.");
                    }
                }
                else
                {
                    byId.Add(key, new Entry(member, field));
                }

                members.Add(member);
                ids?.Add(id);
            }

            return new Snapshot(members.ToArray(), ids?.ToArray(), byId, revision);
        }

        private static bool IdsMatch(Snapshot snapshot)
        {
            for (var index = 0; index < snapshot.Members.Length; index++)
            {
                if (!EqualityComparer<TId>.Default.Equals(snapshot.Ids[index], snapshot.Members[index].Id))
                {
                    return false;
                }
            }

            return true;
        }

        private static Func<TEnumeration[], bool> CreateFieldCheck()
        {
            if (WritableFields.Length == 0)
            {
                return _ => true;
            }

            if (!CanCache || !RuntimeFeature.IsDynamicCodeSupported)
            {
                return members =>
                {
                    foreach (var index in WritableFields)
                    {
                        if (!ReferenceEquals(Fields[index].GetValue(null), members[index]))
                        {
                            return false;
                        }
                    }

                    return true;
                };
            }

            // Compare writable field references without repeating reflection on the warm path.
            var members = Expression.Parameter(typeof(TEnumeration[]));
            Expression matches = Expression.Constant(true);
            foreach (var index in WritableFields)
            {
                var field = Expression.Field(null, Fields[index]);
                var actual = Expression.TypeAs(Expression.Convert(field, typeof(object)), typeof(TEnumeration));
                var expected = Expression.ArrayIndex(members, Expression.Constant(index));
                matches = Expression.AndAlso(matches, Expression.ReferenceEqual(actual, expected));
            }

            return Expression.Lambda<Func<TEnumeration[], bool>>(matches, members).Compile();
        }

        private static bool HasImmutableIdentifier()
        {
            var type = typeof(TId);
            return type.IsPrimitive || type.IsEnum ||
                type == typeof(string) || type == typeof(Guid) || type == typeof(decimal) ||
                type == typeof(DateTime) || type == typeof(DateTimeOffset) || type == typeof(TimeSpan) ||
                type == typeof(DateOnly) || type == typeof(TimeOnly);
        }

        public sealed record Snapshot(
            TEnumeration[] Members,
            TId[] Ids,
            Dictionary<Identifier, Entry> ById,
            long Revision);

        public sealed record Entry(TEnumeration Member, FieldInfo Field);
    }
}
