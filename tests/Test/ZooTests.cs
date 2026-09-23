namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class ZooTests
{
    // Interface cross-cast that succeeds (Pup implements IPet).
    [Test]
    public void PupIsPet() => Assert.AreEqual("pup", Zoo.NameIfPet(new Pup()));

    // Interface cross-cast that fails (Coyote is not IPet).
    [Test]
    public void CoyoteIsWild() => Assert.AreEqual("wild", Zoo.NameIfPet(new Coyote()));

    [Test]
    public void PupCanBePet() => Assert.IsTrue(Zoo.CanBePet(new Pup()));

    [Test]
    public void CoyoteCannotBePet() => Assert.IsFalse(Zoo.CanBePet(new Coyote()));

    // `as` cast to an interface.
    [Test]
    public void PupNameViaAs() => Assert.AreEqual("pup", Zoo.PetNameViaAs(new Pup()));

    [Test]
    public void CoyoteNameViaAs() => Assert.AreEqual("none", Zoo.PetNameViaAs(new Coyote()));
}
