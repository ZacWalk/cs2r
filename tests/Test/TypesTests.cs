namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class TypesTests
{
    [Test]
    public void MinMax()
    {
        var (min, max) = Types.MinMax(7, 3);
        Assert.AreEqual(3, min);
        Assert.AreEqual(7, max);
    }

    [Test]
    public void Spread() => Assert.AreEqual(4, Types.Spread(7, 3));

    [Test]
    public void SamePoint()
    {
        Assert.IsTrue(Types.SamePoint(1, 2, 1, 2));
        Assert.IsFalse(Types.SamePoint(1, 2, 3, 4));
    }

    [Test]
    public void PointX() => Assert.AreEqual(5, Types.PointX(5, 9));

    [Test]
    public void RectangleArea() => Assert.AreEqual(12, Types.RectangleArea(3, 4));

    [TestCase(Direction.North, ExpectedResult = 1)]
    [TestCase(Direction.South, ExpectedResult = -1)]
    [TestCase(Direction.East, ExpectedResult = 0)]
    public int Delta(Direction d) => Types.Delta(d);

    [Test]
    public void DirectionToInt() => Assert.AreEqual(2, Types.DirectionToInt(Direction.South));

    [Test]
    public void IntToDirection() => Assert.AreEqual(Direction.West, Types.IntToDirection(3));

    [Test]
    public void RatioFromWhole() => Assert.AreEqual(6, Types.RatioFromWhole(5));

    [Test]
    public void RatioFromParts() => Assert.AreEqual(5, Types.RatioFromParts(2, 3));

    [Test]
    public void RoundTripsToSouth() => Assert.IsTrue(Types.RoundTripsToSouth(2));

    [Test]
    public void NextClockwise() => Assert.AreEqual(0, Types.NextClockwise(Direction.West));

    [Test]
    public void IndexOrDefault()
    {
        Assert.AreEqual(1, Types.IndexOrDefault(new List<int> { 5, 6, 7 }, 6));
        Assert.AreEqual(-1, Types.IndexOrDefault(new List<int> { 5, 6, 7 }, 99));
    }

    [Test]
    public void NullableReferenceReturn()
    {
        Assert.AreEqual("ready", Types.NameOrDefault(true));
        Assert.AreEqual("missing", Types.NameOrDefault(false));
    }

    [Test]
    public void TypedStructDefault() => Assert.AreEqual(11, Types.TypedStructDefault());

    [Test]
    public void ShiftUShort() => Assert.AreEqual(0x12, Types.ShiftUShort(0x1234));

    [Test]
    public void ConditionalValue()
    {
        Assert.AreEqual("ready", Types.ConditionalValuePresent());
        Assert.AreEqual("missing", Types.ConditionalValueMissing());
    }

    [Test]
    public void ReplacePinnedAscii() => Assert.AreEqual("a-b_c", Types.ReplacePinnedAscii("a/b+c"));

    [Test]
    public void EmptySpanEnd() => Assert.AreEqual(-1, Types.EmptySpanEnd());

    [Test]
    public void SpanLabel() => Assert.AreEqual("span", Types.SpanLabel());

    [Test]
    public void Greeting() => Assert.AreEqual("hello", Types.Greeting());

    [Test]
    public void PlainBoxedTag() => Assert.AreEqual(1, Types.PlainBoxedTag());

    [Test]
    public void GenericBoxedValue() => Assert.AreEqual(7, Types.GenericBoxedValue(7));
}
