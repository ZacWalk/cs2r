namespace ConversionFixture;

/// <summary>An abstract base class with an abstract method and a virtual (default) method.</summary>
public abstract class Animal
{
    public abstract string Sound();

    public virtual string Legs() => "four";

    // A non-virtual base method that calls an abstract one (template-method style).
    public string Announce() => "I say " + Sound();
}

/// <summary>A derived class overriding only the abstract method (inherits the virtual default).</summary>
public class Dog : Animal
{
    public override string Sound() => "Woof";
}

/// <summary>A derived class overriding both, and calling the base's virtual via `base`.</summary>
public class Snake : Animal
{
    public override string Sound() => "Hiss";

    public override string Legs() => "no legs, unlike having " + base.Legs();
}

/// <summary>Exercises inheritance through concrete types and (later) polymorphism.</summary>
public static class AnimalFacts
{
    // Concrete call to an overridden abstract method.
    public static string DogSound() => new Dog().Sound();

    // Concrete call to an INHERITED virtual (default) method.
    public static string DogLegs() => new Dog().Legs();

    // Concrete call to a non-virtual base method that dispatches to the override.
    public static string DogAnnounce() => new Dog().Announce();

    // Concrete call to an OVERRIDDEN virtual method that uses `base`.
    public static string SnakeLegs() => new Snake().Legs();
}

/// <summary>An abstract base with STATE: readonly fields set by a constructor, plus methods that read them.</summary>
public abstract class Vehicle
{
    private readonly string name;
    private readonly int wheels;

    protected Vehicle(string name, int wheels)
    {
        this.name = name;
        this.wheels = wheels;
    }

    // Non-virtual base methods that READ base fields.
    public string Name() => name;

    public int Wheels() => wheels;

    // An abstract method the derived classes provide.
    public abstract string Kind();

    // A virtual method that uses base fields (via methods) AND the abstract method.
    public virtual string Summary() => Name() + " (" + Kind() + ") has " + Wheels() + " wheels";
}

public class Car : Vehicle
{
    public Car() : base("car", 4)
    {
    }

    public override string Kind() => "sedan";
}

public class Motorcycle : Vehicle
{
    public Motorcycle() : base("moto", 2)
    {
    }

    public override string Kind() => "bike";

    public override string Summary() => "Vehicle: " + base.Summary();
}

/// <summary>Exercises stateful inheritance (base fields, constructor chaining, base calls).</summary>
public static class VehicleFacts
{
    public static int CarWheels() => new Car().Wheels();

    public static string CarName() => new Car().Name();

    public static string CarSummary() => new Car().Summary();

    public static string MotoSummary() => new Motorcycle().Summary();
}

/// <summary>
///     An abstract base with PROPERTIES: an abstract get-only property the derived classes provide,
///     plus computed get-only properties (expression-bodied and getter-block) that read a base field
///     and the abstract property. Mirrors the OData Spatial `Geometry`/`Geography` shape.
/// </summary>
public abstract class Shape
{
    private readonly string label;

    protected Shape(string label)
    {
        this.label = label;
    }

    // A readonly-field accessor (as a method, from the stateful-base support).
    public string Label() => label;

    // An abstract get-only property -> a required trait getter.
    public abstract int Area { get; }

    // A computed get-only property (getter block) reading a base field AND the abstract property.
    public string Info
    {
        get { return label + ":" + Area; }
    }

    // A computed get-only property (expression-bodied) reading the abstract property.
    public int DoubleArea => Area * 2;

    // A virtual method reading a computed property (template-method with `base`).
    public virtual string Describe() => "Shape[" + Info + "]";
}

public class Square : Shape
{
    private readonly int side;

    public Square(int side) : base("square")
    {
        this.side = side;
    }

    public override int Area => side * side;
}

public class Disk : Shape
{
    private readonly int radius;

    public Disk(int radius) : base("disk")
    {
        this.radius = radius;
    }

    public override int Area => radius * radius;

    // Overrides the virtual method, reading the inherited computed property.
    public override string Describe() => "Disk[" + Info + "]";
}

/// <summary>Exercises abstract + computed get-only properties on a stateful trait-abstract base.</summary>
public static class ShapeFacts
{
    // Overridden abstract property, read on the concrete type.
    public static int SquareArea() => new Square(4).Area;

    // Computed getter-block property reading a base field + the abstract property.
    public static string SquareInfo() => new Square(4).Info;

    // Computed expression-bodied property reading the abstract property.
    public static int SquareDoubleArea() => new Square(4).DoubleArea;

    // Inherited virtual method reading a computed property.
    public static string SquareDescribe() => new Square(4).Describe();

    // Overridden virtual method reading the inherited computed property.
    public static string DiskDescribe() => new Disk(3).Describe();
}
