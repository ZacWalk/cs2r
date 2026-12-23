namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class AsyncTests
{
    // async Task<int> with `await Task.FromResult(..)`, observed via `.Result`.
    [Test]
    public void Add() => Assert.AreEqual(5, AsyncFacts.Add());

    // Awaits a void `async Task` method and a value-returning one, dropping `.ConfigureAwait(false)`.
    [Test]
    public void SumTo() => Assert.AreEqual(26, AsyncFacts.SumTo());
}
