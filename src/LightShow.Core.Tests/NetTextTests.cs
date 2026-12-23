namespace LightShow.Core.Tests;

public sealed class NetTextTests
{
    [Theory]
    [InlineData("3.1.0", 20, "3.1.0")]
    [InlineData("9.9\r\nxxxxxxxxxxxxxxxxxxxxxxxx", 20, "9.9  xxxxxxxxxxxxxxx")]
    [InlineData("a\u202Eb\u200Bc\u2028d\u2029e\tf", 20, "a b c d e f")]   // bidi override, zero width, line and paragraph separator, tab
    [InlineData("ab\U0001F384cd", 3, "ab")]                               // a surrogate pair is never split
    [InlineData("ab\U0001F384cd", 4, "ab\U0001F384")]
    [InlineData("e\u0301e\u0301", 3, "e\u0301")]                          // nor a letter and its accent
    [InlineData(null, 5, "")]
    public void One_line_blanks_what_does_not_print_and_cuts_between_text_elements(string? text, int max, string expected) =>
        Assert.Equal(expected, NetText.OneLine(text, max));

    [Fact]
    public void A_cut_text_can_end_in_a_mark_that_counts()
    {
        Assert.Equal("abcd…", NetText.OneLine("abcdefgh", 5, "…"));
        Assert.Equal("abcde", NetText.OneLine("abcde", 5, "…"));
        Assert.Equal("a\uFFFDb", NetText.OneLine("a\uD83Cb", 20)); // half a surrogate pair is no text
        Assert.Equal(120, NetText.OneLine(new string('N', 200) + "\nx", 120, "…").Length);
    }
}
