public static class DeepReview
{
    public static int IncrementWraps() { int value = int.MaxValue; value++; return value; }

    public static int CompoundMultiplyWraps() { int value = 65536; value *= 65536; return value; }

    public static long LongMultiplyWraps() => unchecked(long.MaxValue * 2);

    public static uint UIntMultiplyWraps() => unchecked(uint.MaxValue * 2u);

    public static byte ByteShiftCompoundUsesPromotion() { byte value = 1; value <<= 9; return value; }

    public static int ShiftLeftMasked() => 1 << 33;

    public static long ShiftLongMasked() => 1L << 65;

    public static int ShiftRightSigned() => -8 >> 1;

    public static int ShiftLeftCompoundMasked() { var value = 1; value <<= 33; return value; }

    public static char NextChar(char value) { value++; return value; }

    public static char MaxCharWraps() { char value = '\uFFFF'; value++; return value; }

    public static double IncrementFloat() { double value = 1.5; value++; return value; }

    public static float AddFloats(float left, float right) => left + right;

    public static bool FloatDoubleComparison(float left, double right) => left < right;

    public static double WidenFloat(float value) { double widened = value; return widened; }

    public static double PromoteFloatExpression(float value) => value * 2.0;

    public static int AssignmentIndexOnce()
    {
        int[] values = new int[3];
        int index = 0;
        int assigned = values[index++] = 5;
        return assigned * 100 + values[0] * 10 + index;
    }

    public static int CompoundIndexOnce()
    {
        int[] values = { 5, 0 };
        int index = 0;
        int assigned = values[index++] += 3;
        return assigned * 100 + values[0] * 10 + index;
    }

    public static double RoundDown(double value) => Math.Round(value);

    public static double RoundAway(double value) =>
        Math.Round(value, MidpointRounding.AwayFromZero);

    public static int Sign(double value) => Math.Sign(value);

    public static int ConvertRounded(double value) => Convert.ToInt32(value);

    public static double MaxDouble() => new[] { 1.5, 3.5, 2.0 }.Max();

    public static int MaxSelectedLength() =>
        new List<string> { "aa", "b", "cccc" }.Max(value => value.Length);

    public static string AlignInteger() => $"[{7,5}]";

    public static string FormatHex() => $"{7:X4}";

    public static string FormatBool(bool value) => $"{value}";

    public static string FormatNullable(int? value) => $"{value}";

    public static string FormatNullableBool(bool? value) => $"{value}";

    public static string ConvertBool(bool value) => Convert.ToString(value);

    public static string BoolToString(bool value) => value.ToString();

    public static int Utf16Length(string value) => value.Length;

    public static string Utf16Substring(string value) => value.Substring(1, 2);

    public static string Utf16SubstringToEnd(string value) => value.Substring(3);

    public static int Utf16IndexOf(string value, string needle) =>
        value.IndexOf(needle, StringComparison.Ordinal);

    public static char Utf16CharAt(string value) => value[0];

    public static string SplitWithoutEmpty()
    {
        const StringSplitOptions options = StringSplitOptions.RemoveEmptyEntries;
        return string.Join("|", "a,,b".Split(new[] { "," }, options));
    }

    public static int CompareFloats(double left, double right) => left.CompareTo(right);

    public static int RangeStartEvaluatedOnce()
    {
        var start = 3;
        var values = Enumerable.Range(start++, 2).ToList();
        return start * 100 + values[0] + values[1];
    }

    public static int TakeNegativeIsEmpty() => new[] { 1, 2 }.Take(-1).Count();

    public static int SkipNegativeKeepsItems() => new[] { 1, 2 }.Skip(-1).Count();

    public static int RangeAtMax() => Enumerable.Range(int.MaxValue, 1).Sum();

    public static int CompareUtf16Ordinal(string left, string right) =>
        string.Compare(left, right, StringComparison.Ordinal);

    public static bool RemoveReturnsPresence()
    {
        var values = new Dictionary<string, int> { ["one"] = 1 };
        return values.Remove("one") && !values.Remove("one");
    }
}
