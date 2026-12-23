namespace ConversionFixture;

using System.Collections.Generic;
using NUnit.Framework;

[TestFixture]
public class IdiomsTests
{
    [TestCase(95, ExpectedResult = "A")]
    [TestCase(85, ExpectedResult = "B")]
    [TestCase(72, ExpectedResult = "C")]
    [TestCase(61, ExpectedResult = "D")]
    [TestCase(40, ExpectedResult = "F")]
    public string LetterGrade(int score) => Idioms.LetterGrade(score);

    [TestCase(1, 2, ExpectedResult = "NE")]
    [TestCase(1, -2, ExpectedResult = "SE")]
    [TestCase(-1, 2, ExpectedResult = "NW")]
    [TestCase(-1, -2, ExpectedResult = "SW")]
    public string Quadrant(int x, int y) => Idioms.Quadrant(x, y);

    [Test]
    public void Describe() =>
        Assert.AreEqual("Ada (36) from London", Idioms.Describe("Ada", 36, "London"));

    [TestCase(0, ExpectedResult = "sunday")]
    [TestCase(6, ExpectedResult = "saturday")]
    [TestCase(3, ExpectedResult = "weekday")]
    public string DayKind(int weekday) => Idioms.DayKind(weekday);

    [Test]
    public void SortedCsv() =>
        Assert.AreEqual("1,2,3,5,9", Idioms.SortedCsv(new List<int> { 5, 3, 9, 1, 2 }));

    [Test]
    public void FirstNegativeOrFindsNegative() =>
        Assert.AreEqual(-4, Idioms.FirstNegativeOr(new List<int> { 3, 7, -4, 2 }, 0));

    [Test]
    public void FirstNegativeOrFallsBack() =>
        Assert.AreEqual(99, Idioms.FirstNegativeOr(new List<int> { 3, 7, 4, 2 }, 99));

    [Test]
    public void SumParsable() =>
        Assert.AreEqual(6, Idioms.SumParsable(new List<string> { "1", "x", "2", "", "3" }));

    [TestCase(new int[] { -1, -2, -3 }, ExpectedResult = "none")]
    [TestCase(new int[] { 1, 2, 3 }, ExpectedResult = "all")]
    [TestCase(new int[] { -1, 2, 3 }, ExpectedResult = "some")]
    public string DensityLabel(int[] values) => Idioms.DensityLabel(new List<int>(values));
}
