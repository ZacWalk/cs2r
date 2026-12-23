namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class PolyTests
{
    // Upcast concrete -> interface + virtual dispatch.
    [Test]
    public void AreaOfSquare() => Assert.AreEqual(9, Poly.AreaOf(new Sq(3)));

    [Test]
    public void AreaOfRect() => Assert.AreEqual(6, Poly.AreaOf(new Rec(2, 3)));

    // Downcast: `is ConcreteType binding` matches.
    [Test]
    public void SideOfSquare() => Assert.AreEqual(4, Poly.SideOrZero(new Sq(4)));

    // Downcast fails for a different concrete type.
    [Test]
    public void SideOfRectIsZero() => Assert.AreEqual(0, Poly.SideOrZero(new Rec(2, 3)));

    // `as` cast + null check.
    [Test]
    public void SideViaAsSquare() => Assert.AreEqual(5, Poly.SideViaAs(new Sq(5)));

    [Test]
    public void SideViaAsRect() => Assert.AreEqual(-1, Poly.SideViaAs(new Rec(2, 3)));

    // Fallible method called through an interface: succeeds for a valid input,
    [Test]
    public void CheckPositiveOk() => Assert.AreEqual(6, Poly.CheckPositive(3));

    // and throws (propagated through the interface + caller) for an invalid input.
    [Test]
    public void CheckNegativeThrows() => Assert.Throws<ArgumentException>(() => Poly.CheckPositive(-1));

    // A non-throwing sibling implementation called through the same (now-fallible) interface.
    [Test]
    public void CheckDoubled() => Assert.AreEqual(8, Poly.CheckDoubled(4));
}
