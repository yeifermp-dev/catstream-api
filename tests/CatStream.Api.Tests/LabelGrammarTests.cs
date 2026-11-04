using CatStream.Api;

namespace CatStream.Api.Tests;

public class LabelGrammarTests
{
    [Theory]
    [InlineData("cat-a_eating", "cat-a", "eating")]
    [InlineData("cat-b_drinking", "cat-b", "drinking")]
    [InlineData("cat_a_eating", "cat_a", "eating")]
    public void PerCatActivitiesUseTheLabelPrefix(string label, string cat, string activity)
    {
        Assert.True(LabelGrammar.TryParse(label, out var meaning));
        Assert.Equal(cat, meaning.Cat);
        Assert.Equal(activity, meaning.Activity);
    }

    [Fact]
    public void SceneLabelsDoNotInventACatName()
    {
        Assert.True(LabelGrammar.TryParse("cat_present", out var present));
        Assert.Null(present.Cat);
        Assert.Equal("present", present.Activity);

        Assert.True(LabelGrammar.TryParse("human", out var human));
        Assert.Null(human.Cat);
        Assert.Equal("human", human.Activity);

        Assert.True(LabelGrammar.TryParse("empty", out var empty));
        Assert.Null(empty.Cat);
        Assert.Equal("empty", empty.Activity);
    }

    [Theory]
    [InlineData("")]
    [InlineData("eating")]
    [InlineData("_eating")]
    [InlineData("cat-a_present")]
    [InlineData("cat-a eating")]
    [InlineData("unknown-label")]
    public void LabelsOutsideTheWorkerSchemeAreRejected(string label)
    {
        Assert.False(LabelGrammar.TryParse(label, out _));
    }
}
