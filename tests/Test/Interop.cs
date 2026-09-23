namespace ConversionFixture;

/// <summary>
///     Low-level BCL features exercised by real libraries (e.g. CRC32C.NET): BitConverter byte
///     conversions. (P/Invoke declarations and raw pointer types are inherently unportable stubs, so
///     they are exercised via the CRC32C sample, not here, to keep this fixture gap-free.)
/// </summary>
public static class Interop
{
    // BitConverter.GetBytes(uint) -> the value's 4 little-endian bytes.
    public static int LowByte(uint value) => (int)BitConverter.GetBytes(value)[0];

    public static int HighByte(uint value) => (int)BitConverter.GetBytes(value)[3];
}
