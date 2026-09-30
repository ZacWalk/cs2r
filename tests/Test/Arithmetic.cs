namespace ConversionFixture;

/// <summary>Integer/floating arithmetic, casts, width promotion and bit operations.</summary>
public static class Arithmetic
{
    // C# integer division truncates toward zero; Rust `/` on integers does the same.
    public static int IntDivide(int a, int b) => a / b;

    // Integer remainder. C# `%` follows sign of dividend; Rust `%` matches.
    public static int Remainder(int a, int b) => a % b;

    // A bare integer literal in a double context is promoted to a double (7 / 2 stays int,
    // but 7.0 / 2 is 3.5). Exercises the float-literal-promotion lowering.
    public static double RealDivide(double a, double b) => a / b;

    // `long` arithmetic must stay 64-bit (i64), not overflow to i32.
    public static long BigProduct(long a, long b) => a * b;

    // Mixed-width bit xor: `hash ^= b` where hash is u64/long and b is a byte needs a width cast.
    public static long XorFold(long seed, int b) => seed ^ b;

    // Left/right shifts.
    public static int ShiftLeft(int value, int by) => value << by;

    public static int ShiftRight(int value, int by) => value >> by;

    // Explicit narrowing cast double -> int truncates.
    public static int Truncate(double value) => (int)value;

    // char <-> int conversions (Rust only allows `u8 as char`, so this funnels through u8).
    public static char NextLetter(char c) => (char)(c + 1);

    // Unary negation and absolute value via Math.
    public static int AbsDiff(int a, int b) => Math.Abs(a - b);

    // Math helpers.
    public static double Power(double b, double e) => Math.Pow(b, e);

    public static int Max3(int a, int b, int c) => Math.Max(a, Math.Max(b, c));

    // Compound assignment inside a loop (mutable accumulator).
    public static int SumTo(int n)
    {
        int total = 0;
        for (int i = 1; i <= n; i++)
        {
            total += i;
        }

        return total;
    }

    public static int UnsignedShift(int value, int count) => value >>> count;

    public static int UnsignedShiftAssign(sbyte value, int count)
    {
        value >>>= count;
        return value;
    }

    // The index is evaluated before the right-hand side.
    public static string IndexOrder()
    {
        var values = new int[3];
        var i = 0;
        values[i++] = i;
        values[i] = i++;
        values[i] += ++i;
        return $"{values[0]} {values[1]} {values[2]} {i}";
    }
}
