public abstract class ReviewShape;

public sealed class ReviewCircle : ReviewShape;

public sealed class ReviewSquare : ReviewShape;

public sealed class ReviewCounter
{
    public int Hits;

    public int Visit(ReviewShape shape)
    {
        switch (shape)
        {
            case ReviewCircle circle:
                Hits++;
                break;
        }

        return Hits;
    }
}

public interface IReviewReader
{
    int Next();
}

public sealed class ReviewReader : IReviewReader
{
    public int Next() => 7;
}

public interface IReviewWriter
{
    void Write();
}

public sealed class ThrowingReviewWriter : IReviewWriter
{
    public void Write()
    {
        throw new InvalidOperationException();
    }
}

public sealed class SafeReviewWriter : IReviewWriter
{
    public void Write() { }
}

public sealed class ReviewNode
{
    public int Value;
    public ReviewNode(int value)
    {
        Value = value;
    }
}

public sealed class ReviewPair
{
    public ReviewNode Left;
    public ReviewNode Right;

    public ReviewPair(ReviewNode left, ReviewNode right)
    {
        Left = left;
        Right = right;
    }
}

public sealed class ReviewOwner
{
    public ReviewNode Node;

    public ReviewOwner(ReviewNode node)
    {
        Node = node;
    }
}

public static class BackendReview
{
    private static int FallibleValue(bool shouldThrow)
    {
        if (shouldThrow)
            throw new InvalidOperationException();
        return 42;
    }

    public static int MutatesInsideMatch()
    {
        var counter = new ReviewCounter();
        return counter.Visit(new ReviewCircle());
    }

    public static int CallsFallibleMethodInsideMatch()
    {
        ReviewShape shape = new ReviewCircle();
        var result = 0;
        switch (shape)
        {
            case ReviewCircle circle:
                result = FallibleValue(false);
                break;
        }

        return result;
    }

    public static int FallsThroughBlockExpression(int value)
    {
        var assigned = (value = FallibleValue(false) + value * 0);
        return assigned + value;
    }

    public static int SharesConstructorParameter()
    {
        var node = new ReviewNode(11);
        var pair = new ReviewPair(node, node);
        return pair.Left.Value + pair.Right.Value;
    }

    public static int EscapesThroughAlias(ReviewNode node)
    {
        var alias = node;
        return new ReviewOwner(alias).Node.Value;
    }

    public static int CallsNamedNext(IReviewReader reader) => reader.Next();

    public static int WritesThroughFallibleInterface()
    {
        IReviewWriter writer = new SafeReviewWriter();
        writer.Write();
        return 1;
    }
}
