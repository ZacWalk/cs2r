namespace ConversionFixture;

/// <summary>String operations: concat, interpolation, slicing, case, search, indexing.</summary>
public static class Strings
{
    public static string Concat(string a, string b) => a + b;

    public static string Interpolate(string name, int count) => $"{name}={count}";

    public static string Upper(string s) => s.ToUpper();

    public static string Lower(string s) => s.ToLower();

    public static string Slice(string s, int start, int length) => s.Substring(start, length);

    public static string Tail(string s, int start) => s.Substring(start);

    public static bool StartsWith(string s, string prefix) => s.StartsWith(prefix, StringComparison.Ordinal);

    public static bool EndsWith(string s, string suffix) => s.EndsWith(suffix, StringComparison.Ordinal);

    public static bool Has(string s, string needle) => s.Contains(needle);

    public static int Length(string s) => s.Length;

    public static char CharAt(string s, int index) => s[index];

    // IndexOf with an explicit StringComparison (Ordinal): the byte index, or -1 if not found.
    public static int IndexOfOrdinal(string s, string needle) => s.IndexOf(needle, StringComparison.Ordinal);

    // Static String.Compare with a StringComparison (Ordinal): negative / zero / positive, normalised
    // to -1 / 0 / 1 with Math.Sign.
    public static int CompareOrdinal(string a, string b) => Math.Sign(string.Compare(a, b, StringComparison.Ordinal));

    // `string.Join(sep, items)` over strings -> Rust slice `.join(sep)`.
    public static string JoinCsv(List<string> parts) => string.Join(",", parts);

    // `string.Join(sep, items)` over ints (each rendered via its Display impl).
    public static string JoinInts(List<int> nums) => string.Join("-", nums);

    public static string SplitLines(string value) =>
        string.Join("|", value.Split(new[] { "\r\n", "\r", "\n" }, StringSplitOptions.None));

    public static int WriteUtf8Slice(string value, byte[] destination, int destinationIndex) =>
        System.Text.Encoding.UTF8.GetBytes(value, 1, 2, destination, destinationIndex);

    // Iterate the characters and count vowels — exercises `for c in s.chars()`.
    public static int CountVowels(string s)
    {
        int count = 0;
        foreach (char c in s)
        {
            if (c == 'a' || c == 'e' || c == 'i' || c == 'o' || c == 'u')
            {
                count++;
            }
        }

        return count;
    }
}
