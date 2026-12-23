namespace ConversionFixture;

/// <summary>Collections: List, Dictionary, HashSet, Stack, Queue and arrays.</summary>
public static class Collections
{
    public static byte[] ReturnBytes(byte[] values) => values;

    public static int ForwardBorrowedBytes(byte[] values) => ReturnBytes(values).Length;

    // `KeyValuePair<K,V>` is the `(K, V)` tuple a Rust map iteration already yields; `.Key`/`.Value`
    // read positionally.
    public static string PairKey(KeyValuePair<string, int> pair) => pair.Key;

    public static int PairValue(KeyValuePair<string, int> pair) => pair.Value;

    public static int SumPairValues(List<KeyValuePair<string, int>> pairs)
    {
        int total = 0;
        foreach (var pair in pairs)
        {
            total += pair.Value;
        }

        return total;
    }

    // `IReadOnlyCollection<T>` / `IEnumerable<T>` are sequences -> `Vec<T>`.
    public static int CountReadOnly(IReadOnlyCollection<int> items) => items.Count;

    // `IntPtr` is pointer-sized -> Rust `isize`.
    public static long HandleValue(IntPtr handle) => (long)handle;

    // ---- List ----
    public static int ListSum(List<int> items)
    {
        int total = 0;
        foreach (int x in items)
        {
            total += x;
        }

        return total;
    }

    public static List<int> BuildList(int n)
    {
        var list = new List<int>();
        for (int i = 0; i < n; i++)
        {
            list.Add(i * i);
        }

        return list;
    }

    public static int BuildListWithCapacity(int capacity)
    {
        var list = new List<int>(capacity);
        list.Add(7);
        return list.Count;
    }

    public static int ListCount(List<int> items) => items.Count;

    public static int ListAt(List<int> items, int index) => items[index];

    public static bool ListContains(List<int> items, int value) => items.Contains(value);

    public static int ListIndexOf(List<int> items, int value) => items.IndexOf(value);

    // ---- Dictionary ----
    public static int WordLength(Dictionary<string, int> map, string key)
    {
        if (map.TryGetValue(key, out int value))
        {
            return value;
        }

        return -1;
    }

    public static Dictionary<char, int> CountChars(string s)
    {
        var counts = new Dictionary<char, int>();
        foreach (char c in s)
        {
            if (counts.ContainsKey(c))
            {
                counts[c] = counts[c] + 1;
            }
            else
            {
                counts[c] = 1;
            }
        }

        return counts;
    }

    // ---- HashSet ----
    public static int DistinctCount(List<int> items)
    {
        var seen = new HashSet<int>();
        foreach (int x in items)
        {
            seen.Add(x);
        }

        return seen.Count;
    }

    // ---- Stack ----
    public static int StackTop(List<int> pushes)
    {
        var stack = new Stack<int>();
        foreach (int x in pushes)
        {
            stack.Push(x);
        }

        return stack.Peek();
    }

    // ---- Queue ----
    public static int QueueFirstOut(List<int> enqueues)
    {
        var queue = new Queue<int>();
        foreach (int x in enqueues)
        {
            queue.Enqueue(x);
        }

        return queue.Dequeue();
    }

    // ---- Arrays ----
    public static int ArrayMax(int[] values)
    {
        int max = values[0];
        for (int i = 1; i < values.Length; i++)
        {
            if (values[i] > max)
            {
                max = values[i];
            }
        }

        return max;
    }

    public static int Grid2DSum(int rows, int cols)
    {
        int[,] grid = new int[rows, cols];
        for (int r = 0; r < grid.GetLength(0); r++)
        {
            for (int c = 0; c < grid.GetLength(1); c++)
            {
                grid[r, c] = r + c;
            }
        }

        int total = 0;
        for (int r = 0; r < rows; r++)
        {
            for (int c = 0; c < cols; c++)
            {
                total += grid[r, c];
            }
        }

        return total;
    }
}
