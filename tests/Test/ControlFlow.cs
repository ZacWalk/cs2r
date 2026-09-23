namespace ConversionFixture;

/// <summary>Control flow: conditionals, loops, switch statement/expression, jumps.</summary>
public static class ControlFlow
{
    // if / else-if / else chain.
    public static string Classify(int n)
    {
        if (n < 0)
        {
            return "negative";
        }
        else if (n == 0)
        {
            return "zero";
        }
        else
        {
            return "positive";
        }
    }

    // Ternary conditional.
    public static int Abs(int n) => n < 0 ? -n : n;

    // Post-increment of a PARAMETER used as an array index (`buffer[index++] = v`): the parameter is
    // mutated inside the index sub-expression, so it must be a `mut` binding in Rust.
    public static int PackTwo(int index)
    {
        int[] buffer = new int[8];
        buffer[index++] = 1;
        buffer[index++] = 2;
        return index;
    }

    // for loop with accumulator.
    public static int Factorial(int n)
    {
        int result = 1;
        for (int i = 2; i <= n; i++)
        {
            result *= i;
        }

        return result;
    }

    // while loop.
    public static int CountDigits(int n)
    {
        int count = 0;
        n = Abs(n);
        while (n > 0)
        {
            count++;
            n /= 10;
        }

        return n == 0 && count == 0 ? 1 : count;
    }

    // do-while loop.
    public static int SumDownFrom(int n)
    {
        int total = 0;
        int i = n;
        do
        {
            total += i;
            i--;
        }
        while (i > 0);

        return total;
    }

    // switch statement.
    public static string DayName(int day)
    {
        switch (day)
        {
            case 1: return "Mon";
            case 2: return "Tue";
            case 3: return "Wed";
            default: return "Other";
        }
    }

    // switch expression.
    public static string Sign(int n) => n switch
    {
        < 0 => "neg",
        0 => "zero",
        _ => "pos"
    };

    // A `while(true)` loop whose only exit is an inner `return` (exercises `loop` + `return`).
    public static int FirstMultipleOver(int factor, int threshold)
    {
        int i = 1;
        while (true)
        {
            int product = factor * i;
            if (product > threshold)
            {
                return product;
            }

            i++;
        }
    }

    // `continue` in a BOUNDED for-loop (lowers to a Rust range loop, where `continue` is correct).
    public static int SumEvensUpTo(int n)
    {
        int total = 0;
        for (int i = 0; i <= n; i++)
        {
            if (i % 2 != 0)
            {
                continue;
            }

            total += i;
        }

        return total;
    }

    // `checked { }` block — overflow-checked arithmetic (Rust also checks in debug builds).
    public static int CheckedSum(int a, int b)
    {
        checked
        {
            return a + b;
        }
    }

    // `unchecked { }` block — commonly used for hash mixing; faithful for non-overflowing inputs.
    public static int UncheckedMix(int seed, int value)
    {
        unchecked
        {
            return seed * 31 + value;
        }
    }

    // Nested loops.
    public static int CountPairs(int n)
    {
        int count = 0;
        for (int i = 0; i < n; i++)
        {
            for (int j = i + 1; j < n; j++)
            {
                count++;
            }
        }

        return count;
    }

    // Multi-variable declaration `int x, y;` (uninitialized) — BOTH must be emitted, then assigned.
    public static int SumDeferred(int a, int b)
    {
        int x, y;
        x = a * 2;
        y = b * 3;
        return x + y;
    }

    // Multi-variable declaration with initializers `int p = .., q = ..;`.
    public static int SumInline(int a, int b)
    {
        int p = a + 1, q = b + 2;
        return p + q;
    }
}
