namespace ConversionFixture;

using System;

/// <summary>
///     `try`/`catch` with real recovery: a `throw` (or a call to a throwing method) inside the `try`
///     is caught and handled, matching the C# semantics — not propagated. Under the hood the try body
///     runs inside a `Result`-returning closure and the `catch` handler runs on the matching `Err`.
/// </summary>
public static class CatchRecovery
{
    private static void CheckPositive(int x)
    {
        if (x < 0)
        {
            throw new ArgumentException("negative");
        }
    }

    private static int Parse(string s)
    {
        if (s.Length == 0)
        {
            throw new FormatException("bad input");
        }

        return s.Length;
    }

    // Side-effect try body + general catch: the handler recovers by setting a local.
    public static string Classify(int x)
    {
        string result = "ok";
        try
        {
            CheckPositive(x);
        }
        catch (Exception)
        {
            result = "negative";
        }

        return result;
    }

    // Value-returning try body + general catch: the catch returns a fallback value.
    public static int SafeParse(string s)
    {
        try
        {
            return Parse(s);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    // Typed catch matching a specific Error variant (uncaught types would re-propagate).
    public static string DescribeParse(string s)
    {
        try
        {
            int n = Parse(s);
            return "len=" + n;
        }
        catch (FormatException)
        {
            return "parse-error";
        }
    }
}
