namespace ConversionFixture;

using System.Collections.Generic;
using System.Linq;

/// <summary>
///     More complex, combined scenarios that stress idiomatic codegen: deep if/else-if chains and
///     nested control flow in tail position, multi-way string concatenation, ordering + projection,
///     block-bodied lambdas with early returns, and parse-driven aggregation.
/// </summary>
public static class Idioms
{
    // Deep if / else-if / else chain, every branch in tail position (return the value directly).
    public static string LetterGrade(int score)
    {
        if (score >= 90)
        {
            return "A";
        }
        else if (score >= 80)
        {
            return "B";
        }
        else if (score >= 70)
        {
            return "C";
        }
        else if (score >= 60)
        {
            return "D";
        }
        else
        {
            return "F";
        }
    }

    // Nested control flow in tail position: an if whose branches themselves end in if/else.
    public static string Quadrant(int x, int y)
    {
        if (x >= 0)
        {
            if (y >= 0)
            {
                return "NE";
            }
            else
            {
                return "SE";
            }
        }
        else
        {
            if (y >= 0)
            {
                return "NW";
            }
            else
            {
                return "SW";
            }
        }
    }

    // Multi-operand string concatenation (flattens into a single format!).
    public static string Describe(string name, int age, string city)
    {
        return name + " (" + age + ") from " + city;
    }

    // switch expression over an int, returned directly.
    public static string DayKind(int weekday)
    {
        return weekday switch
        {
            0 => "sunday",
            6 => "saturday",
            _ => "weekday",
        };
    }

    // Order a copy of the input ascending and join into a comma string (ordering + projection + concat).
    public static string SortedCsv(List<int> values)
    {
        var ordered = values.OrderBy(v => v).ToList();
        string result = "";
        for (int i = 0; i < ordered.Count; i++)
        {
            if (i > 0)
            {
                result = result + ",";
            }

            result = result + ordered[i];
        }

        return result;
    }

    // A predicate applied in a loop with an early return; falls back when none match.
    public static int FirstNegativeOr(List<int> values, int fallback)
    {
        foreach (var v in values)
        {
            if (v < 0)
            {
                return v;
            }
        }

        return fallback;
    }

    // Parse-driven aggregation: sum the tokens that parse as integers, ignore the rest.
    public static int SumParsable(List<string> tokens)
    {
        int total = 0;
        foreach (var token in tokens)
        {
            if (int.TryParse(token, out var n))
            {
                total = total + n;
            }
        }

        return total;
    }

    // Count elements passing a predicate (explicit loop), then classify with a nested chain.
    public static string DensityLabel(List<int> values)
    {
        int hits = 0;
        foreach (var v in values)
        {
            if (v > 0)
            {
                hits = hits + 1;
            }
        }

        if (hits == 0)
        {
            return "none";
        }
        else if (hits == values.Count)
        {
            return "all";
        }
        else
        {
            return "some";
        }
    }
}
