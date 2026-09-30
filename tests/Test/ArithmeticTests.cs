namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class ArithmeticTests
{
    [Test]
    public void IntDivide_TruncatesTowardZero()
    {
        Assert.AreEqual(3, Arithmetic.IntDivide(7, 2));
        Assert.AreEqual(-3, Arithmetic.IntDivide(-7, 2));
    }

    [Test]
    public void Remainder_FollowsDividendSign()
    {
        Assert.AreEqual(1, Arithmetic.Remainder(7, 2));
        Assert.AreEqual(-1, Arithmetic.Remainder(-7, 2));
    }

    [Test]
    public void RealDivide_ProducesFraction()
    {
        Assert.AreEqual(3.5, Arithmetic.RealDivide(7.0, 2.0));
        Assert.AreEqual(2.5, Arithmetic.RealDivide(5.0, 2.0));
    }

    [Test]
    public void BigProduct_StaysWide()
    {
        Assert.AreEqual(6000000000L, Arithmetic.BigProduct(3000000000L, 2L));
    }

    [Test]
    public void XorFold_CastsNarrowOperand()
    {
        Assert.AreEqual(255L, Arithmetic.XorFold(0L, 255));
        Assert.AreEqual(0L, Arithmetic.XorFold(255L, 255));
    }

    [Test]
    public void Shifts()
    {
        Assert.AreEqual(8, Arithmetic.ShiftLeft(1, 3));
        Assert.AreEqual(2, Arithmetic.ShiftRight(16, 3));
    }

    [Test]
    public void Truncate_DropsFraction()
    {
        Assert.AreEqual(3, Arithmetic.Truncate(3.9));
    }

    [Test]
    public void NextLetter()
    {
        Assert.AreEqual('b', Arithmetic.NextLetter('a'));
    }

    [Test]
    public void AbsDiff()
    {
        Assert.AreEqual(5, Arithmetic.AbsDiff(2, 7));
        Assert.AreEqual(5, Arithmetic.AbsDiff(7, 2));
    }

    [Test]
    public void Power()
    {
        Assert.AreEqual(8.0, Arithmetic.Power(2.0, 3.0));
    }

    [Test]
    public void Max3()
    {
        Assert.AreEqual(9, Arithmetic.Max3(3, 9, 5));
    }

    [Test]
    public void SumTo()
    {
        Assert.AreEqual(55, Arithmetic.SumTo(10));
    }

    [TestCase(10, 3, ExpectedResult = 3)]
    [TestCase(9, 3, ExpectedResult = 3)]
    [TestCase(1, 2, ExpectedResult = 0)]
    public int IntDivide_Cases(int a, int b) => Arithmetic.IntDivide(a, b);

    [Test]
    public void UnsignedShift()
    {
        Assert.AreEqual(15, Arithmetic.UnsignedShift(-16, 28));
        Assert.AreEqual(-1, Arithmetic.UnsignedShiftAssign(-1, 1));
    }

    [Test]
    public void IndexOrder()
    {
        Assert.AreEqual("1 1 3 3", Arithmetic.IndexOrder());
    }
}
