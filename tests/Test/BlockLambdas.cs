namespace ConversionFixture;

using System;

/// <summary>
///     Block-bodied lambdas (`x => { .. }`, `(a, b) => { .. }`) with statements — locals, `if`,
///     loops, and `return` — passed as `Func` arguments. Mirrors the OData Edm validation-rule
///     style, where the lambda body uses only its own parameters (no outer mutable capture).
/// </summary>
public static class BlockLambdas
{
    private delegate int IntTransform(int value);

    private static int Apply2(int a, int b, Func<int, int, int> op) => op(a, b);

    private static int Apply1(int a, Func<int, int> op) => op(a);

    private static int ApplyNamed(int value, IntTransform transform) => transform(value);

    private static int Double(int value) => value * 2;

    public static int NamedDelegate(int value) => ApplyNamed(value, Double);

    // Multi-param block lambda: `if` + `return`.
    public static int Max(int a, int b) => Apply2(a, b, (x, y) =>
    {
        if (x > y)
        {
            return x;
        }

        return y;
    });

    // Single-param (parenthesized) block lambda: local + `for` loop + `return`.
    public static int TriangularNumber(int n) => Apply1(n, (m) =>
    {
        int total = 0;
        for (int i = 1; i <= m; i++)
        {
            total += i;
        }

        return total;
    });

    // Single-param (bare) block lambda: local + `while` loop + `return`.
    public static int CountDigits(int value) => Apply1(value, v =>
    {
        int count = 0;
        int x = v;
        while (x > 0)
        {
            count++;
            x /= 10;
        }

        return count;
    });
}
