using NUnit.Framework;

[TestFixture]
public class BackendReviewTests
{
    [Test] public void MutationsInMatchArmsAreVisible() => Assert.AreEqual(1, BackendReview.MutatesInsideMatch());
    [Test] public void FallibleCallsInMatchArmsPropagate() => Assert.AreEqual(42, BackendReview.CallsFallibleMethodInsideMatch());
    [Test] public void FallibilityTraversesBlockExpressions() => Assert.AreEqual(84, BackendReview.FallsThroughBlockExpression(0));
    [Test] public void ParametersStoredTwiceAreShared() => Assert.AreEqual(22, BackendReview.SharesConstructorParameter());
    [Test] public void AliasEscapePreservesOwnership() => Assert.AreEqual(13, BackendReview.EscapesThroughAlias(new ReviewNode(13)));
    [Test] public void NonMutatingNextKeepsReadReceiver() => Assert.AreEqual(7, BackendReview.CallsNamedNext(new ReviewReader()));
    [Test] public void EveryInterfaceImplementerHasCompatibleResult() => Assert.AreEqual(1, BackendReview.WritesThroughFallibleInterface());
}
