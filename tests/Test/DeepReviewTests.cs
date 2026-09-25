using NUnit.Framework;

[TestFixture]
public class DeepReviewTests
{
    [Test] public void IncrementWraps() => Assert.AreEqual(int.MinValue, DeepReview.IncrementWraps());
    [Test] public void CompoundMultiplyWraps() => Assert.AreEqual(0, DeepReview.CompoundMultiplyWraps());
    [Test] public void LongMultiplyWraps() => Assert.AreEqual(unchecked(long.MaxValue * 2), DeepReview.LongMultiplyWraps());
    [Test] public void UIntMultiplyWraps() => Assert.AreEqual(unchecked(uint.MaxValue * 2u), DeepReview.UIntMultiplyWraps());
    [Test] public void ByteCompoundShiftUsesIntPromotion() => Assert.AreEqual((byte)0, DeepReview.ByteShiftCompoundUsesPromotion());
    [Test] public void ShiftLeftIsMasked() => Assert.AreEqual(2, DeepReview.ShiftLeftMasked());
    [Test] public void LongShiftIsMasked() => Assert.AreEqual(2L, DeepReview.ShiftLongMasked());
    [Test] public void ShiftRightIsArithmetic() => Assert.AreEqual(-4, DeepReview.ShiftRightSigned());
    [Test] public void CompoundShiftLeftIsMasked() => Assert.AreEqual(2, DeepReview.ShiftLeftCompoundMasked());
    [Test] public void CharIncrement() => Assert.AreEqual('b', DeepReview.NextChar('a'));
    [Test] public void CharIncrementWraps() => Assert.AreEqual('\0', DeepReview.MaxCharWraps());
    [Test] public void FloatIncrementUsesFloatingLiteral() => Assert.AreEqual(2.5, DeepReview.IncrementFloat());
    [Test] public void FloatUsesSinglePrecision() =>
        Assert.AreEqual(16777216f, DeepReview.AddFloats(16777216f, 1f));
    [Test] public void FloatDoubleComparisonPromotes() =>
        Assert.IsTrue(DeepReview.FloatDoubleComparison(1.5f, 2.0));
    [Test] public void FloatAssignmentWideningPromotes() =>
        Assert.AreEqual(1.5, DeepReview.WidenFloat(1.5f));
    [Test] public void FloatExpressionWideningPromotes() =>
        Assert.AreEqual(3.0, DeepReview.PromoteFloatExpression(1.5f));
    [Test] public void AssignmentEvaluatesIndexOnce() => Assert.AreEqual(551, DeepReview.AssignmentIndexOnce());
    [Test] public void CompoundAssignmentEvaluatesIndexOnce() => Assert.AreEqual(881, DeepReview.CompoundIndexOnce());
    [Test] public void RoundUsesTiesToEven() => Assert.AreEqual(2.0, DeepReview.RoundDown(2.5));
    [Test] public void RoundUpUsesTiesToEven() => Assert.AreEqual(4.0, DeepReview.RoundDown(3.5));
    [Test] public void RoundNegativeUsesTiesToEven() => Assert.AreEqual(-2.0, DeepReview.RoundDown(-2.5));
    [Test] public void RoundUsesAwayFromZero() => Assert.AreEqual(3.0, DeepReview.RoundAway(2.5));
    [Test] public void NegativeRoundUsesAwayFromZero() => Assert.AreEqual(-3.0, DeepReview.RoundAway(-2.5));
    [Test] public void FloatSignZeroIsZero() => Assert.AreEqual(0, DeepReview.Sign(0.0));
    [Test] public void FloatSignPreservesDirection() => Assert.AreEqual(-1, DeepReview.Sign(-3.0));
    [Test] public void ConvertRoundsToEven() => Assert.AreEqual(4, DeepReview.ConvertRounded(3.5));
    [Test] public void ConvertRoundsDownToEven() => Assert.AreEqual(2, DeepReview.ConvertRounded(2.5));
    [Test] public void MaxDoubleIsOwned() => Assert.AreEqual(3.5, DeepReview.MaxDouble());
    [Test] public void MaxSelectorIsApplied() => Assert.AreEqual(4, DeepReview.MaxSelectedLength());
    [Test] public void AlignmentIsApplied() => Assert.AreEqual("[    7]", DeepReview.AlignInteger());
    [Test] public void HexFormatIsApplied() => Assert.AreEqual("0007", DeepReview.FormatHex());
    [Test] public void BoolUsesClrCasing() => Assert.AreEqual("True|False", DeepReview.FormatBool(true) + "|" + DeepReview.FormatBool(false));
    [Test] public void NullableInterpolationHandlesValue() => Assert.AreEqual("7", DeepReview.FormatNullable(7));
    [Test] public void NullableInterpolationHandlesNull() => Assert.AreEqual("", DeepReview.FormatNullable(null));
    [Test] public void NullableBoolInterpolationUsesClrCasing() => Assert.AreEqual("False", DeepReview.FormatNullableBool(false));
    [Test] public void ConvertBoolUsesClrCasing() => Assert.AreEqual("True", DeepReview.ConvertBool(true));
    [Test] public void BoolToStringUsesClrCasing() => Assert.AreEqual("False", DeepReview.BoolToString(false));
    [Test] public void LengthCountsUtf16CodeUnits() => Assert.AreEqual(3, DeepReview.Utf16Length("é😀"));
    [Test] public void SubstringUsesUtf16Range() => Assert.AreEqual("😀", DeepReview.Utf16Substring("é😀x"));
    [Test] public void SubstringToEndUsesUtf16Offset() => Assert.AreEqual("x", DeepReview.Utf16SubstringToEnd("é😀x"));
    [Test] public void IndexOfUsesUtf16Offset() => Assert.AreEqual(1, DeepReview.Utf16IndexOf("é😀x", "😀"));
    [Test] public void StringIndexUsesUtf16Offset() => Assert.AreEqual('é', DeepReview.Utf16CharAt("é😀"));
    [Test] public void SplitReadsSemanticOptions() => Assert.AreEqual("a|b", DeepReview.SplitWithoutEmpty());
    [Test] public void FloatCompareOrdersValues() => Assert.AreEqual(-1, DeepReview.CompareFloats(1.5, 2.0));
    [Test] public void FloatCompareHandlesNaN() => Assert.AreEqual(-1, DeepReview.CompareFloats(double.NaN, 1.0));
    [Test] public void FloatCompareTreatsNaNsAsEqual() => Assert.AreEqual(0, DeepReview.CompareFloats(double.NaN, double.NaN));
    [Test] public void RangeStartIsEvaluatedOnce() => Assert.AreEqual(407, DeepReview.RangeStartEvaluatedOnce());
    [Test] public void NegativeTakeIsEmpty() => Assert.AreEqual(0, DeepReview.TakeNegativeIsEmpty());
    [Test] public void NegativeSkipKeepsAllItems() => Assert.AreEqual(2, DeepReview.SkipNegativeKeepsItems());
    [Test] public void RangeCanEndAtIntMax() => Assert.AreEqual(int.MaxValue, DeepReview.RangeAtMax());
    [Test] public void OrdinalCompareUsesUtf16Order() => Assert.AreEqual(-2048, DeepReview.CompareUtf16Ordinal("\U00010000", "\uE000"));
    [Test] public void DictionaryRemoveReturnsBoolean() => Assert.IsTrue(DeepReview.RemoveReturnsPresence());
}
