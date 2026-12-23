using System.Buffers.Binary;
using System.Numerics;
using System.Security.Cryptography;

namespace MoliSync.Client.Security;

/// <summary>
/// Pure-C#, zero-dependency, NativeAOT-compatible BLAKE3-256 implementation
/// following the official BLAKE3 specification. Used to compute and verify
/// per-chunk data-plane frame digests identically to the Android client.
/// </summary>
public sealed class Blake3
{
    public const int HashSize = 32;

    private const int BlockLen = 64;
    private const int ChunkLen = 1024;

    private const uint FlagChunkStart = 1u << 0;
    private const uint FlagChunkEnd = 1u << 1;
    private const uint FlagParent = 1u << 2;
    private const uint FlagRoot = 1u << 3;

    private static readonly uint[] Iv =
    {
        0x6A09E667u, 0xBB67AE85u, 0x3C6EF372u, 0xA54FF53Au,
        0x510E527Fu, 0x9B05688Cu, 0x1F83D9ABu, 0x5BE0CD19u,
    };

    private static readonly int[] MsgPermutation =
    {
        2, 6, 3, 10, 7, 0, 4, 13, 1, 11, 12, 5, 9, 14, 15, 8,
    };

    private readonly uint[][] _cvStack = new uint[54][];
    private int _cvStackLen;

    private readonly uint[] _chunkCv = new uint[8];
    private ulong _chunkCounter;
    private readonly byte[] _block = new byte[BlockLen];
    private int _blockLen;
    private int _blocksCompressed;

    public Blake3()
    {
        Array.Copy(Iv, _chunkCv, 8);
    }

    public static byte[] Hash(ReadOnlySpan<byte> data)
    {
        var hasher = new Blake3();
        hasher.Update(data);
        return hasher.FinalizeHash();
    }

    public static string HashHex(ReadOnlySpan<byte> data) =>
        Convert.ToHexString(Hash(data)).ToLowerInvariant();

    public static bool IsAllZero(ReadOnlySpan<byte> hash)
    {
        byte acc = 0;
        for (var i = 0; i < hash.Length; i++)
        {
            acc |= hash[i];
        }
        return acc == 0;
    }

    public static bool FixedTimeEquals(ReadOnlySpan<byte> left, ReadOnlySpan<byte> right) =>
        CryptographicOperations.FixedTimeEquals(left, right);

    public void Update(ReadOnlySpan<byte> input)
    {
        while (!input.IsEmpty)
        {
            if (ChunkLength() == ChunkLen)
            {
                var chunkCv = FinishCurrentChunkOutput().ChainingValue();
                var totalChunks = _chunkCounter + 1;
                AddChunkChainingValue(chunkCv, totalChunks);
                ResetChunk(totalChunks);
            }

            var want = ChunkLen - ChunkLength();
            var take = Math.Min(want, input.Length);
            UpdateChunk(input[..take]);
            input = input[take..];
        }
    }

    public byte[] FinalizeHash()
    {
        var output = FinishCurrentChunkOutput();
        var parentNodesRemaining = _cvStackLen;
        while (parentNodesRemaining > 0)
        {
            parentNodesRemaining--;
            output = CreateParentOutput(_cvStack[parentNodesRemaining], output.ChainingValue());
        }
        return output.RootOutputBytes();
    }

    private int ChunkLength() => _blocksCompressed * BlockLen + _blockLen;

    private void ResetChunk(ulong counter)
    {
        Array.Copy(Iv, _chunkCv, 8);
        _chunkCounter = counter;
        Array.Clear(_block);
        _blockLen = 0;
        _blocksCompressed = 0;
    }

    private void UpdateChunk(ReadOnlySpan<byte> input)
    {
        while (!input.IsEmpty)
        {
            if (_blockLen == BlockLen)
            {
                var blockWords = WordsFromLittleEndianBytes(_block);
                var flags = _blocksCompressed == 0 ? FlagChunkStart : 0u;
                var compressed = Compress(_chunkCv, blockWords, _chunkCounter, BlockLen, flags);
                Array.Copy(compressed, _chunkCv, 8);
                _blocksCompressed++;
                Array.Clear(_block);
                _blockLen = 0;
            }

            var want = BlockLen - _blockLen;
            var take = Math.Min(want, input.Length);
            input[..take].CopyTo(_block.AsSpan(_blockLen));
            _blockLen += take;
            input = input[take..];
        }
    }

    private Output FinishCurrentChunkOutput()
    {
        var padded = new byte[BlockLen];
        _block.AsSpan(0, _blockLen).CopyTo(padded);
        var blockWords = WordsFromLittleEndianBytes(padded);
        var flags = (_blocksCompressed == 0 ? FlagChunkStart : 0u) | FlagChunkEnd;
        var cvCopy = new uint[8];
        Array.Copy(_chunkCv, cvCopy, 8);
        return new Output(cvCopy, blockWords, _chunkCounter, (uint)_blockLen, flags);
    }

    private void AddChunkChainingValue(uint[] newCv, ulong totalChunks)
    {
        while ((totalChunks & 1UL) == 0)
        {
            var left = _cvStack[--_cvStackLen];
            newCv = CreateParentOutput(left, newCv).ChainingValue();
            totalChunks >>= 1;
        }
        _cvStack[_cvStackLen++] = newCv;
    }

    private static Output CreateParentOutput(uint[] leftChildCv, uint[] rightChildCv)
    {
        var blockWords = new uint[16];
        Array.Copy(leftChildCv, 0, blockWords, 0, 8);
        Array.Copy(rightChildCv, 0, blockWords, 8, 8);
        var cvCopy = new uint[8];
        Array.Copy(Iv, cvCopy, 8);
        return new Output(cvCopy, blockWords, 0UL, BlockLen, FlagParent);
    }

    private static uint[] WordsFromLittleEndianBytes(ReadOnlySpan<byte> bytes)
    {
        var words = new uint[16];
        for (var i = 0; i < 16; i++)
        {
            words[i] = BinaryPrimitives.ReadUInt32LittleEndian(bytes.Slice(i * 4, 4));
        }
        return words;
    }

    private static uint[] Compress(
        uint[] chainingValue,
        uint[] blockWords,
        ulong counter,
        uint blockLen,
        uint flags)
    {
        var state = new uint[16];
        Array.Copy(chainingValue, 0, state, 0, 8);
        state[8] = Iv[0];
        state[9] = Iv[1];
        state[10] = Iv[2];
        state[11] = Iv[3];
        state[12] = (uint)counter;
        state[13] = (uint)(counter >> 32);
        state[14] = blockLen;
        state[15] = flags;

        var m = new uint[16];
        Array.Copy(blockWords, m, 16);
        var permuted = new uint[16];

        for (var round = 0; round < 7; round++)
        {
            Round(state, m);
            if (round < 6)
            {
                for (var i = 0; i < 16; i++)
                {
                    permuted[i] = m[MsgPermutation[i]];
                }
                Array.Copy(permuted, m, 16);
            }
        }

        for (var i = 0; i < 8; i++)
        {
            state[i] ^= state[i + 8];
            state[i + 8] ^= chainingValue[i];
        }
        return state;
    }

    private static void Round(uint[] state, uint[] m)
    {
        // Column step
        G(state, 0, 4, 8, 12, m[0], m[1]);
        G(state, 1, 5, 9, 13, m[2], m[3]);
        G(state, 2, 6, 10, 14, m[4], m[5]);
        G(state, 3, 7, 11, 15, m[6], m[7]);
        // Diagonal step
        G(state, 0, 5, 10, 15, m[8], m[9]);
        G(state, 1, 6, 11, 12, m[10], m[11]);
        G(state, 2, 7, 8, 13, m[12], m[13]);
        G(state, 3, 4, 9, 14, m[14], m[15]);
    }

    private static void G(uint[] state, int a, int b, int c, int d, uint mx, uint my)
    {
        state[a] = unchecked(state[a] + state[b] + mx);
        state[d] = BitOperations.RotateRight(state[d] ^ state[a], 16);
        state[c] = unchecked(state[c] + state[d]);
        state[b] = BitOperations.RotateRight(state[b] ^ state[c], 12);
        state[a] = unchecked(state[a] + state[b] + my);
        state[d] = BitOperations.RotateRight(state[d] ^ state[a], 8);
        state[c] = unchecked(state[c] + state[d]);
        state[b] = BitOperations.RotateRight(state[b] ^ state[c], 7);
    }

    private readonly struct Output
    {
        private readonly uint[] _inputCv;
        private readonly uint[] _blockWords;
        private readonly ulong _counter;
        private readonly uint _blockLen;
        private readonly uint _flags;

        public Output(uint[] inputCv, uint[] blockWords, ulong counter, uint blockLen, uint flags)
        {
            _inputCv = inputCv;
            _blockWords = blockWords;
            _counter = counter;
            _blockLen = blockLen;
            _flags = flags;
        }

        public uint[] ChainingValue()
        {
            var words = Compress(_inputCv, _blockWords, _counter, _blockLen, _flags);
            var cv = new uint[8];
            Array.Copy(words, cv, 8);
            return cv;
        }

        public byte[] RootOutputBytes()
        {
            var words = Compress(_inputCv, _blockWords, 0UL, _blockLen, _flags | FlagRoot);
            var output = new byte[HashSize];
            for (var i = 0; i < 8; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(output.AsSpan(i * 4, 4), words[i]);
            }
            return output;
        }
    }
}
