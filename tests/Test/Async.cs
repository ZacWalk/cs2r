namespace ConversionFixture;

using System.Threading.Tasks;

/// <summary>
///     Async methods that are lowered to blocking, synchronous Rust: `async` is dropped, `Task&lt;T&gt;`
///     becomes `T`, `await expr` becomes `expr`, and the scheduling wrappers (`Task.FromResult`,
///     `Task.CompletedTask`, `.ConfigureAwait(false)`) are stripped. Mirrors the OData Edm CSDL
///     serializers' async style.
/// </summary>
public static class AsyncMath
{
    // `async Task<int>` -> `fn add_async(a, b) -> i32`; `await Task.FromResult(x)` -> `x`.
    public static async Task<int> AddAsync(int a, int b)
    {
        return await Task.FromResult(a + b);
    }

    // `async Task` (no result) -> a `void` fn; `await Task.CompletedTask` in statement position -> `();`.
    private static async Task NoOpAsync()
    {
        await Task.CompletedTask;
    }

    // Awaits a void async method AND another value-returning async method (dropping
    // `.ConfigureAwait(false)`) inside a loop.
    public static async Task<int> SumToAsync(int n)
    {
        int total = 0;
        for (int i = 1; i <= n; i++)
        {
            await NoOpAsync();
            total += await AddAsync(total, i).ConfigureAwait(false);
        }

        return total;
    }
}

/// <summary>Observes async results synchronously (as the ported NUnit tests must).</summary>
public static class AsyncFacts
{
    // `.Result` on a (now synchronous) task is a no-op.
    public static int Add() => AsyncMath.AddAsync(2, 3).Result;

    public static int SumTo() => AsyncMath.SumToAsync(4).Result;
}
