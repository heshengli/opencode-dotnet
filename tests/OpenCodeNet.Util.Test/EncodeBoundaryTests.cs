using OpenCodeNet.Util;
using Xunit;

namespace OpenCodeNet.Util.Test;

public class EncodeBoundaryTests
{
    [Theory]
    [InlineData("", "")]
    [InlineData("hello", "aGVsbG8")]
    [InlineData("✓ à la mode", "4pyTIMOgIGxhIG1vZGU")]
    [InlineData("a+b/c=", "YStiL2M9")]
    public void Base64Url_RoundTrips(string input, string expected)
    {
        var encoded = EncodeUtil.Base64Encode(input);
        Assert.Equal(expected, encoded);
        Assert.Equal(input, EncodeUtil.Base64Decode(encoded));
    }

    [Fact]
    public void BytesBase64_RoundTrips()
    {
        var bytes = new byte[] { 0, 1, 2, 127, 128, 255 };
        Assert.Equal(bytes, EncodeUtil.Base64ToBytes(EncodeUtil.BytesToBase64(bytes)));
    }

    [Fact]
    public void Checksum_MatchesFnv1aBase36()
    {
        Assert.Null(EncodeUtil.Checksum(""));
        Assert.Null(EncodeUtil.Checksum(null));
        // FNV-1a 32 of "hello" = 0x4f9f2cab = 1335831723 -> base36 "m3bicr"
        Assert.Equal("m3bicr", EncodeUtil.Checksum("hello"));
    }

    [Fact]
    public void SampledChecksum_UsesLengthPrefixForLargeContent()
    {
        var large = new string('a', 600_000);
        var sampled = EncodeUtil.SampledChecksum(large);
        Assert.NotNull(sampled);
        Assert.StartsWith("600000:", sampled);
        Assert.Equal(5, sampled!.Count(c => c == ':'));
        Assert.Equal(EncodeUtil.Checksum("hello"), EncodeUtil.SampledChecksum("hello", 500_000));
    }

    [Theory]
    [InlineData("abc", "a9993e364706816aba3e25717850c26c9cd0d89d")]
    [InlineData("", "da39a3ee5e6b4b0d3255bfef95601890afd80709")]
    public void Hash_Fast_MatchesSha1(string input, string expected) => Assert.Equal(expected, Hash.Fast(input));

    [Fact]
    public void Hash_Sha256_MatchesKnownVector()
    {
        Assert.Equal("e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855", Hash.Sha256(""));
        Assert.Equal(Hash.Sha256(System.Text.Encoding.UTF8.GetBytes("abc")), Hash.Sha256("abc"));
    }

    [Theory]
    [InlineData(0, "0ms")]
    [InlineData(850, "850ms")]
    [InlineData(999, "999ms")]
    [InlineData(1000, "1.0s")]
    [InlineData(12400, "12.4s")]
    [InlineData(60_000, "1m 0s")]
    [InlineData(185_000, "3m 5s")]
    [InlineData(3_600_000, "1h 0m")]
    [InlineData(7_800_000, "2h 10m")]
    [InlineData(86_400_000, "1d 0h")]
    [InlineData(100_800_000, "1d 4h")]
    public void Duration_FormatsCompactly(long ms, string expected) =>
        Assert.Equal(expected, EncodeUtil.Duration(ms));

    [Fact]
    public void Uuid_IsUniqueAndCanonical()
    {
        var a = EncodeUtil.Uuid();
        var b = EncodeUtil.Uuid();
        Assert.NotEqual(a, b);
        Assert.True(Guid.TryParse(a, out _));
        Assert.Equal(36, a.Length);
    }

    [Fact]
    public void IsRecord_ExcludesArraysAndStrings()
    {
        Assert.True(EncodeUtil.IsRecord(new Dictionary<string, object?>()));
        Assert.True(EncodeUtil.IsRecord(new { A = 1 }));
        Assert.False(EncodeUtil.IsRecord("text"));
        Assert.False(EncodeUtil.IsRecord(new[] { 1, 2 }));
        Assert.False(EncodeUtil.IsRecord(new List<int>()));
        Assert.False(EncodeUtil.IsRecord(null));
    }

    [Fact]
    public async Task Retry_RetriesTransientErrorsThenSucceeds()
    {
        var calls = 0;
        var result = await RetryUtil.RetryAsync(() =>
        {
            calls++;
            if (calls < 3) throw new IOException("network connection was lost");
            return Task.FromResult("ok");
        }, new RetryOptions { DelayMs = 1, Attempts = 4 });
        Assert.Equal("ok", result);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task Retry_PassesThroughNonTransientImmediately()
    {
        var calls = 0;
        await Assert.ThrowsAsync<ArgumentException>(() => RetryUtil.RetryAsync<int>(() =>
        {
            calls++;
            throw new ArgumentException("bad input");
        }, new RetryOptions { DelayMs = 1 }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task Retry_RespectsAttemptsAndRetryIf()
    {
        var calls = 0;
        await Assert.ThrowsAsync<InvalidOperationException>(() => RetryUtil.RetryAsync<int>(() =>
        {
            calls++;
            throw new InvalidOperationException("custom");
        }, new RetryOptions { Attempts = 2, DelayMs = 1, RetryIf = _ => true }));
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Jitter_StaysWithinThirtyPercent()
    {
        for (var i = 0; i < 100; i++)
        {
            var j = RetryUtil.Jitter(100);
            Assert.InRange(j, 70, 130);
        }
    }

    [Theory]
    [InlineData("😀", 1, "")]
    [InlineData("😀", 2, "😀")]
    [InlineData("ab😀cd", 4, "ab😀")]
    [InlineData("hello", 3, "hel")]
    [InlineData("hello", 10, "hello")]
    public void TextBoundary_Head_SplitsOnCodePoints(string text, int limit, string expected) =>
        Assert.Equal(expected, TextBoundary.Head(text, limit));

    [Theory]
    [InlineData("😀", 1, "")]
    [InlineData("😀", 2, "😀")]
    [InlineData("ab😀cd", 4, "😀cd")]
    [InlineData("hello", 3, "llo")]
    public void TextBoundary_Tail_SplitsOnCodePoints(string text, int limit, string expected) =>
        Assert.Equal(expected, TextBoundary.Tail(text, limit));

    [Fact]
    public void FormatExecuteOutput_IndentsJsonAndSplitsSections()
    {
        var result = TextBoundary.FormatExecuteOutput("{\"a\":1}\n\nWarnings:\nbe careful");
        Assert.Contains("\n  \"a\": 1", result.Json);
        Assert.Equal("Warnings:\nbe careful", result.Rest);
        Assert.Equal($"{result.Json}\n\n{result.Rest}", result.Text);
        var plain = TextBoundary.FormatExecuteOutput("plain text");
        Assert.Null(plain.Json);
        Assert.Null(plain.Rest);
        Assert.Equal("plain text", plain.Text);
    }

    [Fact]
    public void ActivityCalendar_ClipsTo53WeeksAndComputesLevels()
    {
        var from = new DateTimeOffset(2025, 1, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var to = new DateTimeOffset(2026, 6, 1, 12, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
        var result = TextBoundary.ActivityCalendar(new Dictionary<string, int> { ["2025-01-02"] = 5 }, from, to, 60);
        Assert.Equal(53, result.Weeks.Count);
        Assert.All(result.Weeks, w => Assert.Equal(7, w.Days.Count));
        Assert.True(result.Clipped);
        Assert.NotEmpty(result.Months);
    }
}
