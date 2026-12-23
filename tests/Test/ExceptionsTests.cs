namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class ExceptionsTests
{
    [Test]
    public void Divide_Valid() => Assert.AreEqual(3, Exceptions.Divide(6, 2));

    [Test]
    public void Divide_ByZero_Throws() =>
        Assert.Throws<DivideByZeroException>(() => Exceptions.Divide(1, 0));

    [Test]
    public void ElementAt_Valid() => Assert.AreEqual(7, Exceptions.ElementAt(new List<int> { 5, 6, 7 }, 2));

    [Test]
    public void ElementAt_OutOfRange_Throws() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Exceptions.ElementAt(new List<int> { 5, 6, 7 }, 10));
}
