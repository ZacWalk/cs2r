using System.Text;

namespace Cs2r;

internal static class Program
{
    private const string Usage = "Usage: cs2r <file.cs>";

    private static int Main(string[] args)
    {
        if (args is ["--help"] or ["-h"])
        {
            Console.WriteLine(Usage);
            return 0;
        }

        if (args.Length != 1)
        {
            Console.Error.WriteLine(Usage);
            return 2;
        }

        try
        {
            var source = File.ReadAllText(args[0], new UTF8Encoding(false, true));
            Console.Write(Transpiler.Translate(source, args[0]));
            return 0;
        }
        catch (TranslationException error)
        {
            Console.Error.WriteLine(error.Message);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Console.Error.WriteLine($"{args[0]}: {error.Message}");
        }
        return 1;
    }
}
