using System.Runtime.CompilerServices;
using System.Text;
using Tedd.Defrag.Core;
using Xunit;

namespace Tedd.Defrag.Tests;

public class StringSlabTests
{
    [Fact]
    public void StringHandleIsFourBytesWithDistinctEmptyAndNoneSentinels()
    {
        Assert.Equal(4, Unsafe.SizeOf<StringHandle>());
        Assert.True(StringHandle.Empty.IsEmpty);
        Assert.False(StringHandle.Empty.IsNone);
        Assert.True(StringHandle.None.IsNone);
        Assert.False(StringHandle.None.IsEmpty);
        Assert.NotEqual(StringHandle.Empty, StringHandle.None);
    }

    [Fact]
    public void DefaultConstructorUsesEightMiBSlabsAndAllocatesLazily()
    {
        var slab = new StringSlab();
        Assert.Equal(8 * 1024 * 1024, slab.SlabSize);
        Assert.Equal(0, slab.SlabCount);
        Assert.Equal(0, slab.BytesAllocated);
        Assert.Equal(0, slab.BytesUsed);
        Assert.Equal(0, slab.StringCount);
    }

    [Fact]
    public void EmptyInputsDoNotAllocateAnySlabs()
    {
        var slab = new StringSlab();
        Assert.Equal(StringHandle.Empty, slab.Add(ReadOnlySpan<char>.Empty));
        Assert.Equal(StringHandle.Empty, slab.AddUtf16Bytes(ReadOnlySpan<byte>.Empty));
        Assert.Equal(StringHandle.Empty, slab.AddUtf8(ReadOnlySpan<byte>.Empty));
        Assert.Equal(0, slab.SlabCount);
        Assert.Equal(0, slab.StringCount);
        Assert.Equal(0, slab.GetUtf8ByteCount(StringHandle.Empty));
        Assert.Equal(0, slab.GetCharCount(StringHandle.Empty));
        Assert.True(slab.GetUtf8Span(StringHandle.Empty).IsEmpty);
        Assert.Equal(string.Empty, slab.GetString(StringHandle.Empty));

        Span<char> buf = stackalloc char[4];
        Assert.True(slab.TryGetChars(StringHandle.Empty, buf, out int written));
        Assert.Equal(0, written);
        Assert.True(slab.TryGetChars(StringHandle.Empty, Span<char>.Empty, out written));
        Assert.Equal(0, written);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(9)]
    [InlineData(31)]
    [InlineData(-1)]
    public void InvalidSlabShiftThrows(int shift)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new StringSlab(shift));
    }

    [Fact]
    public void DereferencingNoneHandleThrowsAcrossReadApis()
    {
        var slab = new StringSlab(slabShift: 10);
        Assert.Throws<ArgumentException>(() => slab.GetUtf8Span(StringHandle.None));
        Assert.Throws<ArgumentException>(() => slab.GetUtf8ByteCount(StringHandle.None));
        Assert.Throws<ArgumentException>(() => slab.GetCharCount(StringHandle.None));
        Assert.Throws<ArgumentException>(() => slab.GetString(StringHandle.None));
        Assert.Throws<ArgumentException>(() =>
        {
            Span<char> buf = stackalloc char[16];
            slab.TryGetChars(StringHandle.None, buf, out _);
        });
    }

    [Fact]
    public void OddLengthUtf16BytesThrows()
    {
        var slab = new StringSlab(slabShift: 10);
        Assert.Throws<ArgumentException>(() => slab.AddUtf16Bytes(new byte[1]));
        Assert.Throws<ArgumentException>(() => slab.AddUtf16Bytes(new byte[3]));
        Assert.Throws<ArgumentException>(() => slab.AddUtf16Bytes(new byte[17]));
    }

    [Fact]
    public void OversizedStringsThrowWithoutAllocatingOrCorruptingSlab()
    {
        var slab = new StringSlab(slabShift: 10); // 1024 bytes total, max payload = 1022
        StringHandle ok = slab.Add("before.txt");
        Assert.Throws<ArgumentException>(() => slab.Add(new string('a', 1023)));
        Assert.Throws<ArgumentException>(() => slab.AddUtf8(new byte[1023]));
        Assert.Equal("before.txt", slab.GetString(ok));
        Assert.Equal(1, slab.StringCount);
        Assert.Equal(1, slab.SlabCount);
    }

    [Fact]
    public void StringsExceedingUshortMaxLengthThrowEvenOnLargeSlabs()
    {
        var slab = new StringSlab(slabShift: 17); // 128 KiB slab (> 65535)
        Assert.Throws<ArgumentException>(() => slab.Add(new string('a', 65536)));
        Assert.Throws<ArgumentException>(() => slab.AddUtf8(new byte[65536]));

        // Exactly ushort.MaxValue (65535 bytes) succeeds!
        string maxAscii = new('m', 65535);
        StringHandle h = slab.Add(maxAscii);
        Assert.Equal(65535, slab.GetUtf8ByteCount(h));
        Assert.Equal(maxAscii, slab.GetString(h));
    }

    [Fact]
    public void ExactSlabBoundaryFitRollsOverCleanlyOnNextInsert()
    {
        // Slab 0 reserves offsets 0..1 for Empty, leaving 1022 bytes.
        var slab = new StringSlab(slabShift: 10);
        string fill = new('a', 1020); // 2-byte prefix + 1020 bytes = 1022 bytes
        StringHandle h0 = slab.Add(fill);
        Assert.Equal(1, slab.SlabCount);
        Assert.Equal(2u, h0.Offset);
        Assert.Equal(1024, slab.BytesUsed);

        StringHandle h1 = slab.Add("next.bin");
        Assert.Equal(2, slab.SlabCount);
        Assert.Equal(1024u, h1.Offset);

        Assert.Equal(fill, slab.GetString(h0));
        Assert.Equal("next.bin", slab.GetString(h1));
    }

    [Fact]
    public void OneByteShortOfFitRollsOverWithoutSplittingString()
    {
        var slab = new StringSlab(slabShift: 10);
        StringHandle h0 = slab.Add(new string('a', 1015)); // uses 2 + 2 + 1015 = 1019 bytes, 5 left
        // Next string needs 2 + 4 = 6 bytes -> must roll over to slab 1 at offset 1024.
        StringHandle h1 = slab.Add("1234");
        Assert.Equal(2, slab.SlabCount);
        Assert.Equal(1024u, h1.Offset);
        Assert.Equal(1015, slab.GetCharCount(h0));
        Assert.Equal("1234", slab.GetString(h1));
    }

    [Theory]
    [InlineData("a")]
    [InlineData("kernel32.dll")]
    [InlineData("file with spaces (1).txt")]
    [InlineData("æøåÆØÅ")]
    [InlineData("日本語ファイル名.txt")]
    [InlineData("emoji_🚀🔥💾_test.bin")]
    [InlineData("mixed_€_£_¥_©_™.doc")]
    public void RoundTripsAllUtf8ByteWidthsAcrossAllAddOverloads(string value)
    {
        var slab = new StringSlab(slabShift: 10);
        StringHandle hChar = slab.Add(value);
        StringHandle hUtf16 = slab.AddUtf16Bytes(Encoding.Unicode.GetBytes(value));
        StringHandle hUtf8 = slab.AddUtf8(Encoding.UTF8.GetBytes(value));

        foreach (StringHandle h in new[] { hChar, hUtf16, hUtf8 })
        {
            Assert.Equal(value, slab.GetString(h));
            Assert.Equal(Encoding.UTF8.GetByteCount(value), slab.GetUtf8ByteCount(h));
            Assert.Equal(value.Length, slab.GetCharCount(h));
            Assert.Equal(Encoding.UTF8.GetBytes(value), slab.GetUtf8Span(h).ToArray());
        }
    }

    [Fact]
    public void MaxNtfsComponentLengthsInAsciiCjkAndSurrogatesRoundTrip()
    {
        var slab = new StringSlab(slabShift: 12);
        string maxAscii = new('z', 255);
        string maxCjk = new('漢', 255); // 765 UTF-8 bytes
        string maxEmoji = string.Concat(Enumerable.Repeat("🚀", 127)); // 254 UTF-16 code units, 508 UTF-8 bytes

        StringHandle h1 = slab.AddUtf16Bytes(Encoding.Unicode.GetBytes(maxAscii));
        StringHandle h2 = slab.AddUtf16Bytes(Encoding.Unicode.GetBytes(maxCjk));
        StringHandle h3 = slab.AddUtf16Bytes(Encoding.Unicode.GetBytes(maxEmoji));

        Assert.Equal(maxAscii, slab.GetString(h1));
        Assert.Equal(maxCjk, slab.GetString(h2));
        Assert.Equal(maxEmoji, slab.GetString(h3));
        Assert.Equal(765, slab.GetUtf8ByteCount(h2));
        Assert.Equal(508, slab.GetUtf8ByteCount(h3));
    }

    [Fact]
    public void TryGetCharsSucceedsOnExactBufferAndFailsOnOneCharShort()
    {
        var slab = new StringSlab(slabShift: 10);
        string sample = "Rapport_æøå_🚀.pdf";
        StringHandle h = slab.Add(sample);

        Span<char> exact = stackalloc char[sample.Length];
        Assert.True(slab.TryGetChars(h, exact, out int written));
        Assert.Equal(sample.Length, written);
        Assert.Equal(sample, exact.ToString());

        Span<char> shortBuf = stackalloc char[sample.Length - 1];
        Assert.False(slab.TryGetChars(h, shortBuf, out int failedWritten));
        Assert.Equal(0, failedWritten);
    }

    [Fact]
    public void RandomizedStressTestAcrossManySlabsPreservesEveryHandle()
    {
        var rng = new Random(1337);
        var slab = new StringSlab(slabShift: 12); // 4 KiB slabs
        const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._- æøå日";
        var entries = new List<(StringHandle Handle, string Expected)>(5000);

        for (int i = 0; i < 5000; i++)
        {
            int len = rng.Next(0, 80);
            char[] chars = new char[len];
            for (int j = 0; j < len; j++) chars[j] = alphabet[rng.Next(alphabet.Length)];
            string s = new(chars);
            StringHandle h = (i % 3) switch
            {
                0 => slab.Add(s),
                1 => slab.AddUtf16Bytes(Encoding.Unicode.GetBytes(s)),
                _ => slab.AddUtf8(Encoding.UTF8.GetBytes(s))
            };
            entries.Add((h, s));
        }

        Assert.True(slab.SlabCount >= 20);
        Span<char> buf = stackalloc char[128];
        foreach (var (handle, expected) in entries)
        {
            Assert.Equal(expected, slab.GetString(handle));
            Assert.Equal(Encoding.UTF8.GetByteCount(expected), slab.GetUtf8ByteCount(handle));
            Assert.True(slab.TryGetChars(handle, buf, out int n));
            Assert.Equal(expected, buf[..n].ToString());
        }
    }
}
