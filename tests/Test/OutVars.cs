namespace ConversionFixture;

public interface IByteSource
{
    bool TryGetBytes(bool present, out byte[] bytes);
}

public sealed class ByteSource : IByteSource
{
    public bool TryGetBytes(bool present, out byte[] bytes)
    {
        bytes = present ? new byte[] { 7, 8 } : null;
        return present;
    }
}

/// <summary>BCL `Try*` with an `out` variable used in an `if` condition -> Rust `if let Some(..)`.</summary>
public static class OutVars
{
    private static void SetValue(out int value)
    {
        value = 42;
    }

    public static int UserOutParameter()
    {
        int value;
        SetValue(out value);
        return value;
    }

    private static void SetBytes(bool present, out byte[]? bytes)
    {
        bytes = present ? new byte[] { 4, 5 } : null;
    }

    public static int NullableOutArray(bool present)
    {
        byte[]? bytes;
        SetBytes(present, out bytes);
        return bytes == null ? -1 : bytes[1];
    }

    private static void ForwardBytes(IByteSource source, bool present, out byte[] bytes)
    {
        source.TryGetBytes(present, out bytes);
    }

    public static int InterfaceNullableOut(bool present)
    {
        byte[] bytes;
        ForwardBytes(new ByteSource(), present, out bytes);
        return bytes == null ? -1 : bytes[0];
    }

    // `int.TryParse(s, out int n)` -> `if let Some(n) = s.parse::<i32>().ok()`.
    public static int ParseOrDefault(string s)
    {
        if (int.TryParse(s, out int n))
        {
            return n;
        }

        return -1;
    }

    // `long.TryParse` with a computed use of the parsed value.
    public static long DoubleParsed(string s)
    {
        if (long.TryParse(s, out long value))
        {
            return value * 2;
        }

        return 0;
    }

    // `bool.TryParse(s, out var r) && r` in EXPRESSION position (not an if/while condition):
    // -> `s.parse::<bool>().map(|r| r).unwrap_or(false)`. True only when s parses AND is true.
    public static bool ToBool(string s) => bool.TryParse(s, out var result) && result;

    // TryParse out-var used in a computed predicate on the RHS of `&&`.
    public static bool IsSmallInt(string s) => int.TryParse(s, out var n) && n >= 0 && n < 100;
}
