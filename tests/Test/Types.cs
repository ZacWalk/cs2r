namespace ConversionFixture;

/// <summary>A positional record — value equality, immutable fields.</summary>
public record Point(int X, int Y);

/// <summary>A readonly struct — value (copy) semantics.</summary>
public readonly struct Rectangle
{
    public Rectangle(int width, int height)
    {
        Width = width;
        Height = height;
    }

    public int Width { get; }

    public int Height { get; }

    public int Area() => Width * Height;
}

/// <summary>A user enum.</summary>
public enum Direction
{
    North,
    East,
    South,
    West
}

public struct MutablePair
{
    public int Left;
    public int Right;
}

/// <summary>A struct with a static readonly field and a static computed property — both read
/// through the TYPE, not an instance.</summary>
public struct Span2
{
    public static readonly Span2 Empty = new Span2(0, -1);

    public static string Label => "span";

    public Span2(int start, int end)
    {
        Start = start;
        End = end;
    }

    public int Start { get; }

    public int End { get; }
}

/// <summary>A static class whose static computed property is read as `Messages.Greeting`.</summary>
public static class Messages
{
    public static string Greeting => "hello";
}

/// <summary>C# overloads type names by GENERIC ARITY; Rust has no such thing, so these two must not
/// land on the same Rust name.</summary>
public sealed class Holder
{
    public int Tag => 1;
}

public sealed class Holder<T>
{
    public Holder(T value)
    {
        Value = value;
    }

    public T Value { get; }
}

public sealed class OptionalNumber
{
    public string Value { get; set; }
}

public sealed class OptionalContainer
{
    public OptionalNumber? Number;
}

/// <summary>Tuples, records, structs, enums and nullable value types.</summary>
public static class Types
{
    // Named-tuple return.
    public static (int Min, int Max) MinMax(int a, int b) => a < b ? (a, b) : (b, a);

    // Tuple deconstruction of the returned tuple.
    public static int Spread(int a, int b)
    {
        var (min, max) = MinMax(a, b);
        return max - min;
    }

    // Record construction + value equality.
    public static bool SamePoint(int ax, int ay, int bx, int by) => new Point(ax, ay) == new Point(bx, by);

    public static int PointX(int x, int y) => new Point(x, y).X;

    // Struct with copy semantics + method.
    public static int RectangleArea(int w, int h) => new Rectangle(w, h).Area();

    // Enum in a switch expression.
    public static int Delta(Direction d) => d switch
    {
        Direction.North => 1,
        Direction.South => -1,
        _ => 0
    };

    // Constructing a type with OVERLOADED constructors from another file (cross-file overload naming).
    public static int RatioFromWhole(int w) => new Ratio(w).Sum();

    public static int RatioFromParts(int n, int d) => new Ratio(n, d).Sum();

    // Enum -> int cast (`(int)d`) and int -> enum cast (`(Direction)n`), then compare/roundtrip.
    public static int DirectionToInt(Direction d) => (int)d;

    public static Direction IntToDirection(int n) => (Direction)n;

    public static bool RoundTripsToSouth(int n) => (Direction)n == Direction.South;

    public static int NextClockwise(Direction d) => ((int)d + 1) % 4;

    // Nullable value type: return null when not found.
    public static int? IndexOf(List<int> items, int value)
    {
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i] == value)
            {
                return i;
            }
        }

        return null;
    }

    // Null-coalescing on the nullable result.
    public static int IndexOrDefault(List<int> items, int value) => IndexOf(items, value) ?? -1;

    public static string MaybeName(bool present)
    {
        if (!present)
        {
            return null;
        }

        return "ready";
    }

    public static string NameOrDefault(bool present) => MaybeName(present) ?? "missing";

    public static int TypedStructDefault()
    {
        MutablePair pair = default;
        pair.Left = 4;
        pair.Right = 7;
        return pair.Left + pair.Right;
    }

    public static int ShiftUShort(ushort value) => value >> 8;

    public static string ConditionalValue(OptionalContainer container) => container.Number?.Value ?? "missing";

    public static string ConditionalValuePresent()
    {
        var container = new OptionalContainer();
        var number = new OptionalNumber();
        number.Value = "ready";
        container.Number = number;
        return ConditionalValue(container);
    }

    public static string ConditionalValueMissing() => ConditionalValue(new OptionalContainer());

    public static unsafe string ReplacePinnedAscii(string value)
    {
        string result = value;
        fixed (char* pointer = result)
        {
            for (int index = 0; index < result.Length; index++)
            {
                if (pointer[index] == '/')
                {
                    pointer[index] = '-';
                }

                if (pointer[index] == '+')
                {
                    pointer[index] = '_';
                }
            }
        }

        return result;
    }

    // Static members read through the TYPE (a struct's static readonly field, a struct's and a
    // static class's static computed property) — none of these has a receiver.
    public static int EmptySpanEnd() => Span2.Empty.End;

    public static string SpanLabel() => Span2.Label;

    public static string Greeting() => Messages.Greeting;

    // Both arities of `Holder` are used, so a collision on the Rust name would not compile.
    public static int PlainBoxedTag() => new Holder().Tag;

    public static int GenericBoxedValue(int value) => new Holder<int>(value).Value;
}
