namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class ControlFlowTests
{
    [TestCase(-5, ExpectedResult = "negative")]
    [TestCase(0, ExpectedResult = "zero")]
    [TestCase(7, ExpectedResult = "positive")]
    public string Classify(int n) => ControlFlow.Classify(n);

    [Test]
    public void Abs()
    {
        Assert.AreEqual(5, ControlFlow.Abs(-5));
        Assert.AreEqual(5, ControlFlow.Abs(5));
    }

    [Test]
    public void Factorial() => Assert.AreEqual(120, ControlFlow.Factorial(5));

    [Test]
    public void PackTwo() => Assert.AreEqual(5, ControlFlow.PackTwo(3));
    [Test]
    public void CountDigits()
    {
        Assert.AreEqual(3, ControlFlow.CountDigits(123));
        Assert.AreEqual(1, ControlFlow.CountDigits(0));
    }

    [Test]
    public void SumDownFrom() => Assert.AreEqual(15, ControlFlow.SumDownFrom(5));

    [TestCase(1, ExpectedResult = "Mon")]
    [TestCase(3, ExpectedResult = "Wed")]
    [TestCase(9, ExpectedResult = "Other")]
    public string DayName(int day) => ControlFlow.DayName(day);

    [TestCase(-2, ExpectedResult = "neg")]
    [TestCase(0, ExpectedResult = "zero")]
    [TestCase(2, ExpectedResult = "pos")]
    public string Sign(int n) => ControlFlow.Sign(n);

    [Test]
    public void FirstMultipleOver() => Assert.AreEqual(12, ControlFlow.FirstMultipleOver(4, 10));

    [Test]
    public void SumEvensUpTo() => Assert.AreEqual(30, ControlFlow.SumEvensUpTo(10));

    [Test]
    public void CheckedSum() => Assert.AreEqual(7, ControlFlow.CheckedSum(3, 4));

    [Test]
    public void UncheckedMix() => Assert.AreEqual(96, ControlFlow.UncheckedMix(3, 3));

    [Test]
    public void CountPairs() => Assert.AreEqual(6, ControlFlow.CountPairs(4));

    [Test]
    public void SumDeferred() => Assert.AreEqual(13, ControlFlow.SumDeferred(2, 3));

    [Test]
    public void SumInline() => Assert.AreEqual(8, ControlFlow.SumInline(2, 3));
}
