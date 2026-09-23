using System;

namespace Examples;

static class Sum
{
    static int SumEvenThrough(int limit)
    {
        int total = 0;
        int value = 2;
        while (value <= limit)
        {
            total = total + value;
            value = value + 2;
        }
        return total;
    }

    static void Main()
    {
        Console.WriteLine("Sum of even numbers through 10:");
        Console.WriteLine(SumEvenThrough(10));
    }
}
