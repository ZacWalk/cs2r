namespace ConversionFixture;

/// <summary>An interface with one implementation.</summary>
public interface IGreeter
{
    string Greet();
}

/// <summary>A class implementing an interface, with a constructor and a field.</summary>
public class Greeter : IGreeter
{
    private readonly string name;

    public Greeter(string name)
    {
        this.name = name;
    }

    public string Greet() => "Hello, " + name;
}

/// <summary>A mutable class: constructor, field, mutating method, computed + get/set properties.</summary>
public class Accumulator
{
    private int total;

    public Accumulator(int start)
    {
        total = start;
    }

    public int Total => total;

    public int Count { get; private set; }

    public void Add(int value)
    {
        total += value;
        Count++;
    }
}

/// <summary>A class with a statement-body (block) computed property — get AND set with logic, over a
/// separate backing field. These lower to `value(&self)` / `set_value(&mut self, value)` methods.</summary>
public class Boxed
{
    private int raw;

    public int Value
    {
        get { return this.raw * 2; }
        set { this.raw = value + 1; }
    }

    public int Raw => this.raw;
}

/// <summary>A class with a nullable reference field (nullable-oblivious `#nullable disable` style: the
/// field is assigned null, so it is modeled `Option<String>`). Exercises the write (null and value),
/// the null test, and member access THROUGH the field.</summary>
public class Slot
{
    public string Content;

    public Slot()
    {
        this.Content = null;
    }

    public bool HasContent()
    {
        return this.Content != null;
    }

    public void Fill(string c)
    {
        this.Content = c;
    }

    // Member access through the nullable field (valid once filled).
    public int ContentLength()
    {
        return this.Content.Length;
    }
}

public class ImplicitSlot
{
    public string Content { get; set; }

    public bool HasContent()
    {
        return this.Content != null;
    }
}

public class NameResolver
{
    public string Value;

    public NameResolver(string value)
    {
        this.Value = value ?? "fallback";
    }
}

/// <summary>A class with OVERLOADED constructors (`new`, `new_2`, ...). Constructed from a DIFFERENT
/// file (see <c>Types</c>), so the constructor overload naming must be deterministic from the symbol,
/// not the per-file overload map.</summary>
public sealed class Ratio
{
    public int Num;
    public int Den;

    public Ratio(int whole)
    {
        this.Num = whole;
        this.Den = 1;
    }

    public Ratio(int num, int den)
    {
        this.Num = num;
        this.Den = den;
    }

    public int Sum() => this.Num + this.Den;
}

/// <summary>Getters that return a non-Copy field (or an element of a collection field) BY VALUE —
/// Rust must clone (moving out of `&self` / a Vec index is E0507).</summary>
public sealed class WordBag
{
    private readonly List<string> words;

    public WordBag(List<string> words)
    {
        this.words = words;
    }

    public List<string> All() => this.words;

    public string At(int i) => this.words[i];
}

/// <summary>Object-model constructs: classes, properties, static members, interfaces, closures.</summary>
public static class ObjectModel
{
    public static int CrossFileInternalMethod() => CrossFileSupport.AddOffset(5);

    public static int CrossFileInternalStatic() => CrossFileSupport.Offset;

    public static bool ObjectBoolPattern(object value, bool gate)
    {
        return gate && value is bool enabled && enabled;
    }

    public static int ObjectMapRoundTrip()
    {
        object stored = new Dictionary<string, object>();
        var values = stored as Dictionary<string, object>;
        if (values == null) return -1;
        values["enabled"] = true;
        return values.Count;
    }

    public static int StringListMapRoundTrip()
    {
        object stored = new Dictionary<string, List<string>>();
        var values = stored as Dictionary<string, List<string>>;
        if (values == null) return -1;
        values["call"] = new List<string> { "request", "response" };
        List<string> bodies;
        if (values.TryGetValue("call", out bodies))
        {
            return bodies.Count;
        }

        return -1;
    }

    // Passing a nullable field's value to a method whose parameter is the (non-null) inner type: the
    // `Option<String>` argument is unwrapped to a `String` at the call site.
    public static int MeasureText(string text) => text.Length;

    public static int FilledSlotMeasured()
    {
        var s = new Slot();
        s.Fill("measured");
        return ObjectModel.MeasureText(s.Content);
    }

    // Implicit integer widening at a call site: `int` argument passed to a `long` parameter.
    public static long AddLong(long a, long b) => a + b;

    public static long WidenAndAdd(int x) => ObjectModel.AddLong(x, 1L);

    // Getter returning a non-Copy field / index by value (cloned in Rust).
    public static int WordBagCount()
    {
        var b = new WordBag(new List<string> { "a", "b", "c" });
        return b.All().Count;
    }

    public static string WordBagAt(int i)
    {
        var b = new WordBag(new List<string> { "x", "y", "z" });
        return b.At(i);
    }

    // Instance construction + interface method call. (Constructs from a string literal: passing a
    // BORROWED string param into a foreign constructor that owns it is a known ownership-solver gap.)
    public static string GreetWorld() => new Greeter("World").Greet();

    // Mutable instance state across method calls.
    public static int AccumulateSum(List<int> values)
    {
        var acc = new Accumulator(0);
        foreach (int v in values)
        {
            acc.Add(v);
        }

        return acc.Total;
    }

    public static int AccumulateCount(List<int> values)
    {
        var acc = new Accumulator(0);
        foreach (int v in values)
        {
            acc.Add(v);
        }

        return acc.Count;
    }

    // A `Func<int,int>` delegate parameter (closure).
    public static int ApplyTwice(int x, Func<int, int> f) => f(f(x));

    // A lambda passed to the delegate parameter.
    public static int AddTwoTwice(int x) => ApplyTwice(x, n => n + 2);

    // Block-bodied computed property: set stores value+1, get returns raw*2.
    public static int BoxedRoundTrip(int input)
    {
        var b = new Boxed();
        b.Value = input;
        return b.Value;
    }

    public static int BoxedRaw(int input)
    {
        var b = new Boxed();
        b.Value = input;
        return b.Raw;
    }

    // A nullable ref field: empty slot has no content; filled slot reports its length.
    public static bool EmptySlotHasContent()
    {
        var s = new Slot();
        return s.HasContent();
    }

    public static bool ImplicitEmptySlotHasContent()
    {
        return new ImplicitSlot().HasContent();
    }

    public static string NullConstructorFallback()
    {
        return new NameResolver(null).Value;
    }

    public static bool FilledSlotHasContent()
    {
        var s = new Slot();
        s.Fill("data");
        return s.HasContent();
    }

    public static int FilledSlotLength()
    {
        var s = new Slot();
        s.Fill("hello");
        return s.ContentLength();
    }
}
