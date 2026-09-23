namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class CollectionsTests
{
    [Test]
    public void ForwardBorrowedBytes() =>
        Assert.AreEqual(3, Collections.ForwardBorrowedBytes(new byte[] { 1, 2, 3 }));

    [Test]
    public void PairKey() =>
        Assert.AreEqual("a", Collections.PairKey(new KeyValuePair<string, int>("a", 1)));

    [Test]
    public void PairValue() =>
        Assert.AreEqual(7, Collections.PairValue(new KeyValuePair<string, int>("a", 7)));

    [Test]
    public void SumPairValues() =>
        Assert.AreEqual(9, Collections.SumPairValues(new List<KeyValuePair<string, int>>
        {
            new KeyValuePair<string, int>("a", 4),
            new KeyValuePair<string, int>("b", 5),
        }));

    [Test]
    public void CountReadOnly() => Assert.AreEqual(3, Collections.CountReadOnly(new List<int> { 1, 2, 3 }));

    [Test]
    public void HandleValue() => Assert.AreEqual(42L, Collections.HandleValue(new IntPtr(42)));

    [Test]
    public void ListSum() => Assert.AreEqual(6, Collections.ListSum(new List<int> { 1, 2, 3 }));

    [Test]
    public void BuildList()
    {
        var list = Collections.BuildList(4);
        Assert.AreEqual(4, list.Count);
        Assert.AreEqual(0, list[0]);
        Assert.AreEqual(9, list[3]);
    }

    [Test]
    public void BuildListWithCapacity() => Assert.AreEqual(1, Collections.BuildListWithCapacity(32));

    [Test]
    public void ListCount() => Assert.AreEqual(3, Collections.ListCount(new List<int> { 5, 6, 7 }));

    [Test]
    public void ListAt() => Assert.AreEqual(6, Collections.ListAt(new List<int> { 5, 6, 7 }, 1));

    [Test]
    public void ListContains()
    {
        Assert.IsTrue(Collections.ListContains(new List<int> { 5, 6, 7 }, 6));
        Assert.IsFalse(Collections.ListContains(new List<int> { 5, 6, 7 }, 9));
    }

    [Test]
    public void ListIndexOf() => Assert.AreEqual(2, Collections.ListIndexOf(new List<int> { 5, 6, 7 }, 7));

    [Test]
    public void WordLength()
    {
        var map = new Dictionary<string, int> { { "cat", 3 }, { "tiger", 5 } };
        Assert.AreEqual(5, Collections.WordLength(map, "tiger"));
        Assert.AreEqual(-1, Collections.WordLength(map, "missing"));
    }

    [Test]
    public void CountChars()
    {
        var counts = Collections.CountChars("banana");
        Assert.AreEqual(3, counts['a']);
        Assert.AreEqual(1, counts['b']);
        Assert.AreEqual(2, counts['n']);
    }

    [Test]
    public void DistinctCount() =>
        Assert.AreEqual(3, Collections.DistinctCount(new List<int> { 1, 2, 2, 3, 3, 3 }));

    [Test]
    public void StackTop() => Assert.AreEqual(3, Collections.StackTop(new List<int> { 1, 2, 3 }));

    [Test]
    public void QueueFirstOut() => Assert.AreEqual(1, Collections.QueueFirstOut(new List<int> { 1, 2, 3 }));

    [Test]
    public void ArrayMax() => Assert.AreEqual(9, Collections.ArrayMax(new int[] { 3, 9, 1, 7 }));

    [Test]
    public void Grid2DSum() => Assert.AreEqual(9, Collections.Grid2DSum(2, 3));
}
