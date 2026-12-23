namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class BlockLambdasTests
{
    [Test]
    public void NamedDelegate() => Assert.AreEqual(12, BlockLambdas.NamedDelegate(6));

    // Multi-param block lambda (`if` + `return`) passed as a Func argument.
    [Test]
    public void MaxFirst() => Assert.AreEqual(7, BlockLambdas.Max(3, 7));

    [Test]
    public void MaxSecond() => Assert.AreEqual(9, BlockLambdas.Max(9, 2));

    // Single-param block lambda with a `for` loop.
    [Test]
    public void Triangular() => Assert.AreEqual(15, BlockLambdas.TriangularNumber(5));

    // Single-param block lambda with a `while` loop.
    [Test]
    public void Digits() => Assert.AreEqual(5, BlockLambdas.CountDigits(12345));
}
