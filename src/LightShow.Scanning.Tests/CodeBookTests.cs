using System.Diagnostics;
using System.Numerics;
using LightShow.Scanning;

namespace LightShow.Scanning.Tests;

public class CodeBookTests
{
    private static bool[] Word(CodeBook book, int id) =>
        Enumerable.Range(0, book.Bits).Select(b => book.IsOn(id, b)).ToArray();

    private static int Distance(bool[] a, bool[] b) => a.Zip(b).Count(p => p.First != p.Second);

    [Theory]
    [InlineData(50)]
    [InlineData(400)]
    [InlineData(1000)]
    public void Codes_are_balanced_and_far_apart(int n)
    {
        var book = CodeBook.Create(n);
        Assert.Equal(n, book.Count);
        Assert.True(book.Bits >= BitOperations.Log2((uint)(n - 1)) + 3);

        var words = Enumerable.Range(0, n).Select(id => Word(book, id)).ToArray();
        int lo = (int)Math.Ceiling(0.35 * book.Bits), hi = (int)Math.Floor(0.65 * book.Bits);
        Assert.All(words, w => Assert.InRange(w.Count(b => b), lo, hi));
        for (var i = 0; i < n; i++)
            for (var j = i + 1; j < n; j++)
                Assert.True(Distance(words[i], words[j]) >= 4, $"codes {i} and {j} too close");
    }

    [Fact]
    public void Thousand_leds_fit_in_18_bits_and_build_fast()
    {
        var sw = Stopwatch.StartNew();
        var book = CodeBook.Create(1000);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"took {sw.ElapsedMilliseconds} ms");
        Assert.True(book.Bits <= 18, $"Bits = {book.Bits}");
    }

    [Fact]
    public void PatternFrame_lists_the_leds_lit_for_a_bit()
    {
        var book = CodeBook.Create(50);
        for (var bit = 0; bit < book.Bits; bit++)
        {
            var frame = book.PatternFrame(bit);
            Assert.Equal(50, frame.Length);
            for (var id = 0; id < 50; id++) Assert.Equal(book.IsOn(id, bit), frame[id]);
        }
    }

    [Theory]
    [InlineData(50)]
    [InlineData(1000)]
    public void Decode_recovers_exact_and_single_error_words_only(int n)
    {
        var book = CodeBook.Create(n);
        for (var id = 0; id < n; id++)
        {
            var word = Word(book, id);
            Assert.Equal(id, book.Decode(word));

            for (var b = 0; b < book.Bits; b++)
            {
                word[b] = !word[b];
                Assert.Equal(id, book.Decode(word));
                word[b] = !word[b];
            }

            word[0] = !word[0];
            word[book.Bits - 1] = !word[book.Bits - 1];
            Assert.Null(book.Decode(word));
        }
    }

    [Fact]
    public void Decode_all_zero_is_null()
    {
        var book = CodeBook.Create(400);
        Assert.Null(book.Decode(new bool[book.Bits]));
    }

    [Fact]
    public void Rejects_bad_input()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => CodeBook.Create(0));
        var book = CodeBook.Create(50);
        Assert.Throws<ArgumentException>(() => book.Decode(new bool[book.Bits + 1]));
    }

    [Fact]
    public void GrayImage_is_row_major_and_validates_size()
    {
        var img = new GrayImage(3, 2, [0, 1, 2, 3, 4, 5]);
        Assert.Equal(3, img.Width);
        Assert.Equal(2, img.Height);
        Assert.Equal(5, img[2, 1]);
        Assert.Equal(1, img[1, 0]);
        Assert.Throws<ArgumentException>(() => new GrayImage(3, 2, new byte[5]));
    }
}
