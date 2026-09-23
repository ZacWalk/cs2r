namespace ConversionFixture;

using System;
using NUnit.Framework;

[TestFixture]
public class BclEnumsTests
{
    // Enum equality comparison (`day == DayOfWeek.Saturday`).
    [Test]
    public void WeekendSaturday() => Assert.IsTrue(BclEnums.IsWeekend(DayOfWeek.Saturday));

    [Test]
    public void WeekdayWednesday() => Assert.IsFalse(BclEnums.IsWeekend(DayOfWeek.Wednesday));

    // Switch over a synthesized BCL enum.
    [Test]
    public void KindWeekend() => Assert.AreEqual("weekend", BclEnums.Kind(DayOfWeek.Sunday));

    [Test]
    public void KindWeekday() => Assert.AreEqual("weekday", BclEnums.Kind(DayOfWeek.Tuesday));

    // Enum value flowing through a local + comparison.
    [Test]
    public void OrdinalMonday() => Assert.AreEqual(1, BclEnums.Ordinal(DayOfWeek.Monday));
}
