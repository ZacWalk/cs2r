namespace ConversionFixture;

using System;

/// <summary>
///     Uses a real BCL enum (`System.DayOfWeek`) that the transpiler doesn't model. Its members are
///     compile-time constants, so it is synthesized into a faithful Rust enum — exercised here in
///     equality comparisons, a `switch`, and as a parameter/argument value (the OData Edm pattern,
///     where enums like `JsonValueKind` appear only in comparisons and switches).
/// </summary>
public static class BclEnums
{
    public static bool IsWeekend(DayOfWeek day) => day == DayOfWeek.Saturday || day == DayOfWeek.Sunday;

    public static string Kind(DayOfWeek day)
    {
        switch (day)
        {
            case DayOfWeek.Saturday:
            case DayOfWeek.Sunday:
                return "weekend";
            default:
                return "weekday";
        }
    }

    public static int Ordinal(DayOfWeek day)
    {
        DayOfWeek d = day;
        if (d == DayOfWeek.Monday)
        {
            return 1;
        }

        return 0;
    }
}
