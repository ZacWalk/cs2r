namespace ConversionFixture;

using System;
using NUnit.Framework;

[TestFixture]
public class TypeTokensTests
{
    [Test]
    public void IntIsInt() => Assert.IsTrue(TypeTokens.IsInt(typeof(int)));

    [Test]
    public void StringIsNotInt() => Assert.IsFalse(TypeTokens.IsInt(typeof(string)));

    [Test]
    public void NotIntTrueForString() => Assert.IsTrue(TypeTokens.IsNotInt(typeof(string)));

    [Test]
    public void ClassifyInt() => Assert.AreEqual("int", TypeTokens.Classify(typeof(int)));

    [Test]
    public void ClassifyString() => Assert.AreEqual("string", TypeTokens.Classify(typeof(string)));

    [Test]
    public void ClassifyOther() => Assert.AreEqual("other", TypeTokens.Classify(typeof(double)));

    [Test]
    public void ReturnsIntType() => Assert.AreEqual(typeof(int), TypeTokens.IntType());
}
