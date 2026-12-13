// MIT-License
// Copyright BridgingIT GmbH - All Rights Reserved

namespace BridgingIT.DevKit.Common;

using System.Runtime.CompilerServices;

public abstract partial class Enumeration<TId, TValue>
{
    private static readonly ConditionalWeakTable<Type, Type> EqualityOverrides = new();

    // Both overloads remain virtual for existing consumers. Forward to an overridden hook
    // only when its counterpart uses the default implementation, so base.Equals can terminate.
    private protected static Type GetEqualityOverride(Type runtimeType, Type wrapperType)
    {
        if (EqualityOverrides.TryGetValue(runtimeType, out var overriddenType))
        {
            return overriddenType;
        }

        return EqualityOverrides.GetValue(runtimeType, type =>
        {
            var genericType = typeof(Enumeration<TId, TValue>);
            var typedMethod = type.GetMethod(nameof(Equals), 0, [wrapperType]);
            var genericMethod = type.GetMethod(nameof(Equals), 0, [genericType]);
            var overridesTyped = typedMethod.DeclaringType != wrapperType &&
                typedMethod.GetBaseDefinition().DeclaringType == wrapperType;
            var overridesGeneric = genericMethod.DeclaringType != wrapperType &&
                genericMethod.GetBaseDefinition().DeclaringType == genericType;

            if (overridesTyped == overridesGeneric)
            {
                return typeof(object);
            }

            return overridesTyped ? wrapperType : genericType;
        });
    }
}
