namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class InheritanceTests
{
    // Overridden abstract method, called on the concrete type.
    [Test]
    public void DogSound() => Assert.AreEqual("Woof", AnimalFacts.DogSound());

    // Inherited virtual (default) method.
    [Test]
    public void DogLegs() => Assert.AreEqual("four", AnimalFacts.DogLegs());

    // Non-virtual base method dispatching to the overridden abstract method.
    [Test]
    public void DogAnnounce() => Assert.AreEqual("I say Woof", AnimalFacts.DogAnnounce());

    // Overridden virtual method that calls `base`.
    [Test]
    public void SnakeLegs() => Assert.AreEqual("no legs, unlike having four", AnimalFacts.SnakeLegs());

    // ---- Stateful base (fields, constructor chaining, base calls) ----

    // Base field read via a base method, through the derived constructor's `: base(...)`.
    [Test]
    public void CarWheels() => Assert.AreEqual(4, VehicleFacts.CarWheels());

    [Test]
    public void CarName() => Assert.AreEqual("car", VehicleFacts.CarName());

    // Inherited virtual method reading base fields + the overridden abstract method.
    [Test]
    public void CarSummary() => Assert.AreEqual("car (sedan) has 4 wheels", VehicleFacts.CarSummary());

    // Overridden virtual calling base, which reads base fields.
    [Test]
    public void MotoSummary() => Assert.AreEqual("Vehicle: moto (bike) has 2 wheels", VehicleFacts.MotoSummary());

    // ---- Abstract + computed get-only properties on a stateful base ----

    // Overridden abstract property.
    [Test]
    public void SquareArea() => Assert.AreEqual(16, ShapeFacts.SquareArea());

    // Computed getter-block property reading a base field + the abstract property.
    [Test]
    public void SquareInfo() => Assert.AreEqual("square:16", ShapeFacts.SquareInfo());

    // Computed expression-bodied property reading the abstract property.
    [Test]
    public void SquareDoubleArea() => Assert.AreEqual(32, ShapeFacts.SquareDoubleArea());

    // Inherited virtual method reading a computed property.
    [Test]
    public void SquareDescribe() => Assert.AreEqual("Shape[square:16]", ShapeFacts.SquareDescribe());

    // Overridden virtual method reading the inherited computed property.
    [Test]
    public void DiskDescribe() => Assert.AreEqual("Disk[disk:9]", ShapeFacts.DiskDescribe());
}
