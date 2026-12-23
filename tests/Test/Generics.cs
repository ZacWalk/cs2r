namespace ConversionFixture;

/// <summary>Generic methods (including generic calls with explicit type arguments).</summary>
public static class Generics
{
    // A generic method whose type parameter appears only in the collection; returns a plain int.
    public static int Count<T>(List<T> items) => items.Count;

    // A generic method returning its argument (generic value flow).
    public static T Echo<T>(T value) => value;

    // A zero-arg generic helper whose type argument can't be inferred from any argument, so the call
    // site MUST emit an explicit turbofish: `new_bucket::<i32>()` — NOT `new_bucket<i32>()`, which Rust
    // parses as the chained comparison `new_bucket < i32 > (..)`.
    private static List<T> NewBucket<T>() => new List<T>();

    public static int EmptyBucketSize() => NewBucket<int>().Count;

    // Overloaded GENERIC methods (distinguished by arity). A call to the 2-arg overload must resolve to
    // `pick_2`, not the 1-arg `pick`: the call site binds to a CONSTRUCTED symbol (`Pick<int>`) that is
    // not equal to the definition (`Pick<T>`), so the overload-suffix lookup must compare via the
    // original definition (else both call sites bind to the 1-arg name -> an arity error).
    private static int Pick<T>(List<T> a) => a.Count;

    private static int Pick<T>(List<T> a, List<T> b) => a.Count + b.Count;

    public static int UsesOnePick() => Pick(new List<int> { 1, 2 });

    public static int UsesTwoPick() => Pick(new List<int> { 1, 2 }, new List<int> { 3 });
}
