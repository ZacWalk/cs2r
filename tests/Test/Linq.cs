namespace ConversionFixture;

/// <summary>LINQ query operators over sequences.</summary>
public static class LinqOps
{
    public static int CountEven(List<int> items) => items.Count(x => x % 2 == 0);

    public static int SumOfSquares(List<int> items) => items.Select(x => x * x).Sum();

    public static bool AnyNegative(List<int> items) => items.Any(x => x < 0);

    public static bool AllPositive(List<int> items) => items.All(x => x > 0);

    public static int FirstOrDefaultEven(List<int> items) => items.FirstOrDefault(x => x % 2 == 0);

    public static int Max(List<int> items) => items.Max();

    public static int Min(List<int> items) => items.Min();

    public static int Sum(List<int> items) => items.Sum();

    public static List<int> SortedAscending(List<int> items) => items.OrderBy(x => x).ToList();

    public static List<int> SortedDescending(List<int> items) => items.OrderByDescending(x => x).ToList();

    public static List<int> WhereEven(List<int> items) => items.Where(x => x % 2 == 0).ToList();

    public static List<int> Doubled(List<int> items) => items.Select(x => x * 2).ToList();
}
