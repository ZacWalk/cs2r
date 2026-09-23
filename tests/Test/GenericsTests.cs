namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class GenericsTests
{
    [Test]
    public void Count() => Assert.AreEqual(3, Generics.Count<int>(new List<int> { 1, 2, 3 }));

    [Test]
    public void Echo() => Assert.AreEqual(42, Generics.Echo<int>(42));

    [Test]
    public void EmptyBucketSize() => Assert.AreEqual(0, Generics.EmptyBucketSize());

    [Test]
    public void UsesOnePick() => Assert.AreEqual(2, Generics.UsesOnePick());

    [Test]
    public void UsesTwoPick() => Assert.AreEqual(3, Generics.UsesTwoPick());
}
