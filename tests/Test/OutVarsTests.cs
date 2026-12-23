namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class OutVarsTests
{
    [Test]
    public void UserOutParameter() => Assert.AreEqual(42, OutVars.UserOutParameter());

    [Test]
    public void NullableOutArray()
    {
        Assert.AreEqual(5, OutVars.NullableOutArray(true));
        Assert.AreEqual(-1, OutVars.NullableOutArray(false));
    }

    [Test]
    public void InterfaceNullableOut()
    {
        Assert.AreEqual(7, OutVars.InterfaceNullableOut(true));
        Assert.AreEqual(-1, OutVars.InterfaceNullableOut(false));
    }

    [Test]
    public void ParseValid() => Assert.AreEqual(42, OutVars.ParseOrDefault("42"));

    [Test]
    public void ParseInvalid() => Assert.AreEqual(-1, OutVars.ParseOrDefault("abc"));

    [Test]
    public void DoubleValid() => Assert.AreEqual(84L, OutVars.DoubleParsed("42"));

    [Test]
    public void DoubleInvalid() => Assert.AreEqual(0L, OutVars.DoubleParsed("x"));

    [TestCase("true", ExpectedResult = true)]
    [TestCase("false", ExpectedResult = false)]
    [TestCase("nonsense", ExpectedResult = false)]
    public bool ToBool(string s) => OutVars.ToBool(s);

    [TestCase("42", ExpectedResult = true)]
    [TestCase("-1", ExpectedResult = false)]
    [TestCase("100", ExpectedResult = false)]
    [TestCase("x", ExpectedResult = false)]
    public bool IsSmallInt(string s) => OutVars.IsSmallInt(s);
}
