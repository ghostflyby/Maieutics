using Maieutics.Frontend;

namespace Maieutics.Product.Tests;

public sealed class MarkdownSearchTextTests
{
    [Theory]
    [InlineData("**wo**rld Hello **world** 你**好**世界", "world Hello world 你好世界")]
    [InlineData("`code **literal**` and [label](https://x)", "code **literal** and label")]
    [InlineData("a &amp; b", "a & b")]
    [InlineData("~~gone~~", "gone")]
    [InlineData("snake_case", "snake_case")]
    [InlineData("| a | b |\n|---|---|\n| c | d |", "a\nb\nc\nd")]
    [InlineData("```js\nlet x = 1;\n```", "let x = 1;")]
    [InlineData("> # hi\n\n- item", "hi\nitem")]
    [InlineData("<b>x</b>", "<b>x</b>")]
    [InlineData("<https://example.com>", "https://example.com")]
    [InlineData("![alt](https://x)", "")]
    [InlineData("[label][ref]\n\n[ref]: https://x", "label")]
    [InlineData("\\*not emphasis\\*", "*not emphasis*")]
    [InlineData("`&amp;`", "&amp;")]
    [InlineData("你_好_世界", "你_好_世界")]
    [InlineData("~gone~", "~gone~")]
    [InlineData("**unclosed", "**unclosed")]
    [InlineData("2 * 3 * 4", "2 * 3 * 4")]
    public void ProjectsMarkdownToRenderedVisibleText(string markdown, string expected)
    {
        Assert.Equal(expected, MarkdownSearchText.Project(markdown));
    }
}
