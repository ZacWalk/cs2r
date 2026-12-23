namespace ConversionFixture;

using NUnit.Framework;

// NOTE: only [Test]/[TestCase] methods are ported to Rust `#[test]`; private helper methods are NOT
// ported, so each test inlines its input list rather than calling a shared helper.
[TestFixture]
public class LinqTests
{
    [Test]
    public void CountEven() => Assert.AreEqual(3, LinqOps.CountEven(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void SumOfSquares() => Assert.AreEqual(110, LinqOps.SumOfSquares(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void AnyNegative()
    {
        Assert.IsFalse(LinqOps.AnyNegative(new List<int> { 5, 2, 8, 1, 4 }));
        Assert.IsTrue(LinqOps.AnyNegative(new List<int> { 1, -2, 3 }));
    }

    [Test]
    public void AllPositive()
    {
        Assert.IsTrue(LinqOps.AllPositive(new List<int> { 5, 2, 8, 1, 4 }));
        Assert.IsFalse(LinqOps.AllPositive(new List<int> { 1, 0, 3 }));
    }

    [Test]
    public void FirstOrDefaultEven() =>
        Assert.AreEqual(2, LinqOps.FirstOrDefaultEven(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void Max() => Assert.AreEqual(8, LinqOps.Max(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void Min() => Assert.AreEqual(1, LinqOps.Min(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void Sum() => Assert.AreEqual(20, LinqOps.Sum(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void SortedAscending() =>
        Assert.AreEqual(new List<int> { 1, 2, 4, 5, 8 }, LinqOps.SortedAscending(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void SortedDescending() =>
        Assert.AreEqual(new List<int> { 8, 5, 4, 2, 1 }, LinqOps.SortedDescending(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void WhereEven() =>
        Assert.AreEqual(new List<int> { 2, 8, 4 }, LinqOps.WhereEven(new List<int> { 5, 2, 8, 1, 4 }));

    [Test]
    public void Doubled() =>
        Assert.AreEqual(new List<int> { 10, 4, 16, 2, 8 }, LinqOps.Doubled(new List<int> { 5, 2, 8, 1, 4 }));
}
