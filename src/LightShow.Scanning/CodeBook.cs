using System.Numerics;

namespace LightShow.Scanning;

/// <summary>
/// Unique binary code word per LED: pairwise Hamming distance ≥ 4 (one misread bit is corrected, two are
/// detected) and roughly half the bits set, so no LED stays dark or lit through the whole pattern sequence.
/// </summary>
public sealed class CodeBook
{
    private const int MinDistance = 4;
    private const int MaxBits = 30;

    private readonly int[] _codes;

    private CodeBook(int bits, int[] codes) => (Bits, _codes) = (bits, codes);

    public int Bits { get; }
    public int Count => _codes.Length;

    public static CodeBook Create(int ledCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ledCount);
        var log2 = ledCount == 1 ? 0 : BitOperations.Log2((uint)(ledCount - 1)) + 1; // ceil(log2 N)
        for (var bits = log2 + 2; bits <= MaxBits; bits++)
            if (Search(ledCount, bits) is { } codes)
                return new CodeBook(bits, codes);
        throw new ArgumentOutOfRangeException(nameof(ledCount), ledCount, $"No code book within {MaxBits} bits.");
    }

    /// <summary>Greedy lexicographic search; null if fewer than <paramref name="count"/> codes fit.</summary>
    private static int[]? Search(int count, int bits)
    {
        int minWeight = (35 * bits + 99) / 100, maxWeight = 65 * bits / 100;
        var codes = new int[count];
        var found = 0;
        for (var word = 0; word < 1 << bits; word++)
        {
            var weight = BitOperations.PopCount((uint)word);
            if (weight < minWeight || weight > maxWeight) continue;

            var ok = true;
            // Newest first: lexicographic neighbours are the likeliest conflicts.
            for (var i = found - 1; i >= 0 && ok; i--)
                ok = BitOperations.PopCount((uint)(word ^ codes[i])) >= MinDistance;
            if (!ok) continue;

            codes[found++] = word;
            if (found == count) return codes;
        }
        return null;
    }

    public bool IsOn(int ledId, int bit)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(bit);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(bit, Bits);
        return (_codes[ledId] >> bit & 1) != 0;
    }

    /// <summary>Which LEDs are lit in pattern frame <paramref name="bit"/>, indexed by LED id.</summary>
    public bool[] PatternFrame(int bit)
    {
        var frame = new bool[Count];
        for (var id = 0; id < frame.Length; id++) frame[id] = IsOn(id, bit);
        return frame;
    }

    /// <summary>LED id of the nearest code if it is at most one bit away, else null.</summary>
    public int? Decode(ReadOnlySpan<bool> bits)
    {
        if (bits.Length != Bits) throw new ArgumentException($"Expected {Bits} bits, got {bits.Length}.", nameof(bits));
        var word = 0;
        for (var i = 0; i < bits.Length; i++)
            if (bits[i]) word |= 1 << i;

        // Distance ≥ 4 between codes means at most one code is within 1 bit.
        for (var id = 0; id < _codes.Length; id++)
            if (BitOperations.PopCount((uint)(word ^ _codes[id])) <= 1)
                return id;
        return null;
    }
}
