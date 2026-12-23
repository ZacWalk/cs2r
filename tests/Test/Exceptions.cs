namespace ConversionFixture;

/// <summary>
///     Exception throwing lowered to real Rust `Result`: a throwing method returns `Result&lt;T&gt;`,
///     `throw` becomes `return Err(Error::…)`, and an `Assert.Throws&lt;T&gt;` test asserts the call
///     returns `Err(Error::T(..))`.
/// </summary>
public static class Exceptions
{
    public static int Divide(int a, int b)
    {
        if (b == 0)
        {
            throw new DivideByZeroException("cannot divide by zero");
        }

        return a / b;
    }

    public static int ElementAt(List<int> items, int index)
    {
        if (index < 0 || index >= items.Count)
        {
            throw new ArgumentOutOfRangeException(nameof(index));
        }

        return items[index];
    }
}
