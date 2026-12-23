using System.Text;
using MoliSync.Client.Security;
using Xunit;

namespace MoliSync.Client.Tests;

public sealed class Blake3Tests
{
    [Fact]
    public void MatchesOfficialTestVectors()
    {
        // Official BLAKE3 test vectors (https://github.com/BLAKE3-team/BLAKE3/blob/master/test_vectors/test_vectors.json)
        // Input of length N is the repeating sequence 0, 1, ..., 250 (mod 251).
        Assert.Equal(
            "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262",
            Blake3.HashHex(MakePattern(0)));
        Assert.Equal(
            "2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213",
            Blake3.HashHex(MakePattern(1)));
        Assert.Equal(
            "4eed7141ea4a5cd4b788606bd23f46e212af9cacebacdc7d1f4c6dc7f2511b98",
            Blake3.HashHex(MakePattern(64)));
        Assert.Equal(
            "de1e5fa0be70df6d2be8fffd0e99ceaa8eb6e8c93a63f2d8d1c30ecb6b263dee",
            Blake3.HashHex(MakePattern(65)));
        Assert.Equal(
            "42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af7",
            Blake3.HashHex(MakePattern(1024)));
        Assert.Equal(
            "d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444",
            Blake3.HashHex(MakePattern(1025)));
        Assert.Equal(
            "e776b6028c7cd22a4d0ba182a8bf62205d2ef576467e838ed6f2529b85fba24a",
            Blake3.HashHex(MakePattern(2048)));
        Assert.Equal(
            "b98cb0ff3623be03326b373de6b9095218513e64f1ee2edd2525c7ad1e5cffd2",
            Blake3.HashHex(MakePattern(3072)));
    }

    [Fact]
    public void StreamingMatchesOneShot()
    {
        var data = MakePattern(10000);
        var oneShot = Blake3.Hash(data);

        var hasher = new Blake3();
        hasher.Update(data.AsSpan(0, 17));
        hasher.Update(data.AsSpan(17, 1024));
        hasher.Update(data.AsSpan(1041, 4096));
        hasher.Update(data.AsSpan(5137));

        Assert.Equal(oneShot, hasher.FinalizeHash());
    }

    [Fact]
    public void ZeroCheckDetectsAllZeroHashes()
    {
        Assert.True(Blake3.IsAllZero(new byte[Blake3.HashSize]));
        Assert.False(Blake3.IsAllZero(Blake3.Hash(Encoding.UTF8.GetBytes("hello"))));
    }

    private static byte[] MakePattern(int length)
    {
        var bytes = new byte[length];
        for (var i = 0; i < length; i++)
        {
            bytes[i] = (byte)(i % 251);
        }
        return bytes;
    }
}
