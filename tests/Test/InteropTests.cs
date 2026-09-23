namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class InteropTests
{
    // 0x11223344: little-endian bytes are [0x44, 0x33, 0x22, 0x11].
    [Test]
    public void LowByte() => Assert.AreEqual(0x44, Interop.LowByte(0x11223344u));

    [Test]
    public void HighByte() => Assert.AreEqual(0x11, Interop.HighByte(0x11223344u));
}
