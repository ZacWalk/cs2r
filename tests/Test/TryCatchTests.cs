namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class TryCatchTests
{
    // try/catch happy path.
    [Test]
    public void Sum() => Assert.AreEqual(7, TryCatch.Sum(3, 4));

    // finally runs after the try body.
    [Test]
    public void WithFinally() => Assert.AreEqual(105, TryCatch.WithFinally(5));

    // try/catch/finally: body result plus finally increment.
    [Test]
    public void Combined() => Assert.AreEqual(13, TryCatch.Combined(3, 4));
}
