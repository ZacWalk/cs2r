namespace ConversionFixture;

public interface IAnimal
{
    string Sound();
}

public interface IPet
{
    string PetName();
}

public sealed class Pup : IAnimal, IPet
{
    public string Sound() => "woof";

    public string PetName() => "pup";
}

public sealed class Coyote : IAnimal
{
    public string Sound() => "howl";
}

/// <summary>Interface-to-interface downcast (`x is IOther`) via generated cross-cast methods.</summary>
public static class Zoo
{
    // `is InterfaceType binding` — cross-cast to another interface, then dispatch on it.
    public static string NameIfPet(IAnimal a)
    {
        if (a is IPet pet)
        {
            return pet.PetName();
        }

        return "wild";
    }

    // `is InterfaceType` (no binding) as a bool.
    public static bool CanBePet(IAnimal a) => a is IPet;

    // `as` cast to an interface + null check.
    public static string PetNameViaAs(IAnimal a)
    {
        IPet pet = a as IPet;
        if (pet != null)
        {
            return pet.PetName();
        }

        return "none";
    }
}
