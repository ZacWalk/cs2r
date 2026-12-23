namespace ConversionFixture;

using System;

/// <summary>
///     `try`/`catch`/`finally` under the transpiler's panic-based model: a `throw` panics and is not
///     caught, so the `catch` recovery is dropped (exceptions panic, matching `throw` -> `panic!`);
///     a `finally` block always runs and is appended after the body. Tests cover the happy (no-throw)
///     path, which is what the panic model preserves.
/// </summary>
public static class TryCatch
{
    // try/catch happy path: the body runs, the catch is never needed.
    public static int Sum(int a, int b)
    {
        int result = 0;
        try
        {
            result = a + b;
        }
        catch (Exception)
        {
            result = -1;
        }

        return result;
    }

    // try/finally: the finally block runs after the (non-returning) try body.
    public static int WithFinally(int x)
    {
        int total = 0;
        try
        {
            total += x;
        }
        finally
        {
            total += 100;
        }

        return total;
    }

    // try/catch/finally combined, happy path.
    public static int Combined(int a, int b)
    {
        int total = 0;
        try
        {
            total = a * b;
        }
        catch (ArithmeticException)
        {
            total = 0;
        }
        finally
        {
            total += 1;
        }

        return total;
    }
}
