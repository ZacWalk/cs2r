namespace ConversionFixture;

public interface IShape
{
    int Area();
}

public sealed class Sq : IShape
{
    private readonly int side;

    public Sq(int side)
    {
        this.side = side;
    }

    public int Area() => side * side;

    public int Side() => side;
}

public sealed class Rec : IShape
{
    private readonly int w;
    private readonly int h;

    public Rec(int w, int h)
    {
        this.w = w;
        this.h = h;
    }

    public int Area() => w * h;
}

/// <summary>An interface with a method whose implementation can throw. The implementing class's
/// method is fallible (lowers to `Result`), so the interface trait method + its forwarding stub must
/// also be `Result`, and a caller through the interface threads the failure.</summary>
public interface IChecker
{
    int Check(int value);
}

public sealed class PositiveChecker : IChecker
{
    public int Check(int value)
    {
        if (value < 0)
        {
            throw new ArgumentException("negative");
        }

        return value * 2;
    }
}

/// <summary>A SIBLING implementation of <c>IChecker</c> that never throws. Because a sibling
/// (<c>PositiveChecker</c>) is fallible, the trait method is `Result`, so this non-throwing impl's
/// forwarding stub must wrap its value in `Ok(..)`.</summary>
public sealed class DoublingChecker : IChecker
{
    public int Check(int value) => value + value;
}

public static class Poly
{
    // Upcast a concrete type to an interface + virtual dispatch.
    public static int AreaOf(IShape s) => s.Area();

    // Downcast: `is ConcreteType binding`.
    public static int SideOrZero(IShape s)
    {
        if (s is Sq sq)
        {
            return sq.Side();
        }

        return 0;
    }

    // `as` cast to a concrete type + null check.
    public static int SideViaAs(IShape s)
    {
        Sq sq = s as Sq;
        if (sq != null)
        {
            return sq.Side();
        }

        return -1;
    }

    // Call a fallible method THROUGH the interface (trait object): the failure must thread out.
    public static int CheckVia(IChecker c, int value) => c.Check(value);

    public static int CheckPositive(int value) => CheckVia(new PositiveChecker(), value);

    // The non-throwing sibling implementation, also called through the interface.
    public static int CheckDoubled(int value) => CheckVia(new DoublingChecker(), value);
}