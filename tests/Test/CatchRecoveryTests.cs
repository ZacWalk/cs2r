namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class CatchRecoveryTests
{
    // Side-effect try body, general catch recovers by setting a local.
    [Test]
    public void ClassifyOk() => Assert.AreEqual("ok", CatchRecovery.Classify(5));

    [Test]
    public void ClassifyNegative() => Assert.AreEqual("negative", CatchRecovery.Classify(-1));

    // Value-returning try body, general catch returns a fallback.
    [Test]
    public void SafeParseValid() => Assert.AreEqual(5, CatchRecovery.SafeParse("hello"));

    [Test]
    public void SafeParseBad() => Assert.AreEqual(-1, CatchRecovery.SafeParse(""));

    // Typed catch matching the thrown FormatException.
    [Test]
    public void DescribeValid() => Assert.AreEqual("len=5", CatchRecovery.DescribeParse("hello"));

    [Test]
    public void DescribeBad() => Assert.AreEqual("parse-error", CatchRecovery.DescribeParse(""));
}
