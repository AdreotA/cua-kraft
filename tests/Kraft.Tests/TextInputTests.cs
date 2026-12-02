using Kraft;
using Xunit;

namespace Kraft.Tests;

public class TextInputTests
{
    [Theory]
    [InlineData(@"\\127.0.0.1\a", @"\\127.0.0.1\", "a")]
    [InlineData("x", "", "x")]
    [InlineData("ab😀", "ab", "😀")]          // surrogate pair stays together
    [InlineData("line\n", "line\n", null)]    // control character at the end: whole text via WM_SETTEXT
    [InlineData("", "", null)]
    public void SplitLastKeepsLastCharacterForKeystroke(string text, string head, string tail)
    {
        var (h, t) = TextInput.SplitLast(text);
        Assert.Equal(head, h);
        Assert.Equal(tail, t);
        Assert.Equal(text, h + (t ?? ""));
    }

    [Fact]
    public void CharsTurnsLineBreaksIntoEnter()
    {
        Assert.Equal("a\rb\rc\r", new string(TextInput.Chars("a\r\nb\nc\r").ToArray()));
    }
}
