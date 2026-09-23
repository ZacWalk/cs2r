namespace ConversionFixture;

using System;

/// <summary>
///     `typeof(X)` and `System.Type` modelled with Rust's `std::any::TypeId` — the faithful identity
///     token: equality comparisons and returning a `Type` work (reflection over members is not modelled).
/// </summary>
public static class TypeTokens
{
    public static bool IsInt(Type t) => t == typeof(int);

    public static bool IsNotInt(Type t) => t != typeof(int);

    public static string Classify(Type t)
    {
        if (t == typeof(int))
        {
            return "int";
        }

        if (t == typeof(string))
        {
            return "string";
        }

        return "other";
    }

    public static Type IntType() => typeof(int);
}
