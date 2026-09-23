namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class StringsTests
{
    [Test]
    public void Concat() => Assert.AreEqual("foobar", Strings.Concat("foo", "bar"));

    [Test]
    public void Interpolate() => Assert.AreEqual("x=3", Strings.Interpolate("x", 3));

    [Test]
    public void Upper() => Assert.AreEqual("HELLO", Strings.Upper("hello"));

    [Test]
    public void Lower() => Assert.AreEqual("hello", Strings.Lower("HELLO"));

    [Test]
    public void Slice() => Assert.AreEqual("ell", Strings.Slice("hello", 1, 3));

    [Test]
    public void Tail() => Assert.AreEqual("llo", Strings.Tail("hello", 2));

    [Test]
    public void StartsWith()
    {
        Assert.IsTrue(Strings.StartsWith("hello", "he"));
        Assert.IsFalse(Strings.StartsWith("hello", "lo"));
    }

    [Test]
    public void EndsWith()
    {
        Assert.IsTrue(Strings.EndsWith("hello", "lo"));
        Assert.IsFalse(Strings.EndsWith("hello", "he"));
    }

    [Test]
    public void Has()
    {
        Assert.IsTrue(Strings.Has("hello", "ell"));
        Assert.IsFalse(Strings.Has("hello", "xyz"));
    }

    [Test]
    public void Length() => Assert.AreEqual(5, Strings.Length("hello"));

    [Test]
    public void CharAt() => Assert.AreEqual('e', Strings.CharAt("hello", 1));

    [Test]
    public void IndexOfOrdinal()
    {
        Assert.AreEqual(2, Strings.IndexOfOrdinal("hello", "ll"));
        Assert.AreEqual(-1, Strings.IndexOfOrdinal("hello", "xyz"));
    }

    [Test]
    public void CompareOrdinal()
    {
        Assert.AreEqual(0, Strings.CompareOrdinal("a", "a"));
        Assert.AreEqual(-1, Strings.CompareOrdinal("a", "b"));
        Assert.AreEqual(1, Strings.CompareOrdinal("b", "a"));
    }

    [Test]
    public void CountVowels() => Assert.AreEqual(2, Strings.CountVowels("hello"));

    [Test]
    public void JoinCsv() =>
        Assert.AreEqual("a,b,c", Strings.JoinCsv(new List<string> { "a", "b", "c" }));

    [Test]
    public void JoinInts() =>
        Assert.AreEqual("1-2-3", Strings.JoinInts(new List<int> { 1, 2, 3 }));

    [Test]
    public void SplitLines() => Assert.AreEqual("a|b||", Strings.SplitLines("a\r\nb\n\n"));

    [Test]
    public void WriteUtf8Slice()
    {
        var destination = new byte[6];
        Assert.AreEqual(2, Strings.WriteUtf8Slice("abcd", destination, 2));
        Assert.AreEqual(0, destination[0]);
        Assert.AreEqual(0, destination[1]);
        Assert.AreEqual((byte)'b', destination[2]);
        Assert.AreEqual((byte)'c', destination[3]);
        Assert.AreEqual(0, destination[4]);
        Assert.AreEqual(0, destination[5]);
    }
}
