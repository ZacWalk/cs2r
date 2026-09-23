namespace ConversionFixture;

using NUnit.Framework;

[TestFixture]
public class ObjectModelTests
{
    [Test]
    public void CrossFileInternalMethod() => Assert.AreEqual(12, ObjectModel.CrossFileInternalMethod());

    [Test]
    public void CrossFileInternalStatic() => Assert.AreEqual(7, ObjectModel.CrossFileInternalStatic());

    [Test]
    public void ObjectBoolPattern() => Assert.IsTrue(ObjectModel.ObjectBoolPattern(true, true));

    [Test]
    public void ObjectMapRoundTrip() => Assert.AreEqual(1, ObjectModel.ObjectMapRoundTrip());

    [Test]
    public void StringListMapRoundTrip() => Assert.AreEqual(2, ObjectModel.StringListMapRoundTrip());

    [Test]
    public void GreetWorld() => Assert.AreEqual("Hello, World", ObjectModel.GreetWorld());

    [Test]
    public void AccumulateSum() => Assert.AreEqual(6, ObjectModel.AccumulateSum(new List<int> { 1, 2, 3 }));

    [Test]
    public void AccumulateCount() => Assert.AreEqual(3, ObjectModel.AccumulateCount(new List<int> { 1, 2, 3 }));

    [Test]
    public void ApplyTwice() => Assert.AreEqual(5, ObjectModel.ApplyTwice(3, n => n + 1));

    [Test]
    public void AddTwoTwice() => Assert.AreEqual(7, ObjectModel.AddTwoTwice(3));

    // set stores input+1, get returns raw*2 -> (5+1)*2 = 12.
    [Test]
    public void BoxedRoundTrip() => Assert.AreEqual(12, ObjectModel.BoxedRoundTrip(5));

    [Test]
    public void BoxedRaw() => Assert.AreEqual(6, ObjectModel.BoxedRaw(5));

    [Test]
    public void EmptySlotHasContent() => Assert.IsFalse(ObjectModel.EmptySlotHasContent());

    [Test]
    public void ImplicitEmptySlotHasContent() => Assert.IsFalse(ObjectModel.ImplicitEmptySlotHasContent());

    [Test]
    public void NullConstructorFallback() => Assert.AreEqual("fallback", ObjectModel.NullConstructorFallback());

    [Test]
    public void FilledSlotHasContent() => Assert.IsTrue(ObjectModel.FilledSlotHasContent());

    [Test]
    public void FilledSlotLength() => Assert.AreEqual(5, ObjectModel.FilledSlotLength());

    [Test]
    public void FilledSlotMeasured() => Assert.AreEqual(8, ObjectModel.FilledSlotMeasured());

    [Test]
    public void WidenAndAdd() => Assert.AreEqual(6L, ObjectModel.WidenAndAdd(5));

    [Test]
    public void WordBagCount() => Assert.AreEqual(3, ObjectModel.WordBagCount());

    [Test]
    public void WordBagAt() => Assert.AreEqual("y", ObjectModel.WordBagAt(1));
}
