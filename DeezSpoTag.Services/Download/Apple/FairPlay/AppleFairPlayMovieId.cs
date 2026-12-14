// Ported from amcore-hiro-go v1.2.0 fairplay/movieid.go. SyngUp/amcore-hiro-go
// commit b7345e4325ddd281b621d4f9f2cde5058dc361b0. Modified 2026-12-12:
// translated from Go to C#. Upstream is licensed under the GNU AGPL v3; see
// LICENSE.amcore-hiro-go.txt in this directory.

using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>
/// Generates FairPlay movieIds: 8 big-endian non-zero bytes from the upstream
/// per-word-twist MT19937 generator xor-ed with 0x47.
/// </summary>
public static class AppleFairPlayMovieId
{
    private const int MtN = 624;
    private const int MtM = 397;
    private const uint MtMatrixA = 0x9908B0DF;
    private const uint MtUpperMask = 0x80000000;
    private const uint MtLowerMask = 0x7FFFFFFF;
    private const uint MtInitMult = 0x6C078965;
    private const byte MovieIdXor = 0x47;

    /// <summary>Returns a freshly generated valid 64-bit movieId.</summary>
    public static ulong Generate() => new Generator().NextMovieId();

    /// <summary>Returns a deterministic 64-bit movieId for the given seed.</summary>
    public static ulong GenerateSeeded(uint seed) => new Generator(seed).NextMovieId();

    /// <summary>Reports whether movieId has no 0x00 bytes in its 8-byte big-endian encoding.</summary>
    public static bool IsValid(ulong movieId)
    {
        Span<byte> buf = stackalloc byte[8];
        BinaryPrimitives.WriteUInt64BigEndian(buf, movieId);
        return !buf.Contains((byte)0);
    }

    private sealed class Generator
    {
        private readonly uint[] _mt = new uint[MtN];
        private int _mti;

        internal Generator()
            : this(MixEntropySeed())
        {
        }

        internal Generator(uint seed)
        {
            _mt[0] = seed;
            unchecked
            {
                for (var i = 1; i < MtN; i++)
                {
                    var prev = _mt[i - 1];
                    _mt[i] = MtInitMult * (prev ^ (prev >> 30)) + (uint)i;
                }
            }
        }

        private static uint MixEntropySeed()
        {
            Span<byte> raw = stackalloc byte[12];
            RandomNumberGenerator.Fill(raw);
            var arc4 = new[]
            {
                BinaryPrimitives.ReadUInt32LittleEndian(raw[0..4]),
                BinaryPrimitives.ReadUInt32LittleEndian(raw[4..8]),
                BinaryPrimitives.ReadUInt32LittleEndian(raw[8..12]),
            };
            var ns0 = DateTimeOffset.UtcNow.Ticks / 10; // 100ns ticks -> ns
            var ns1 = DateTimeOffset.UtcNow.Ticks / 10;
            var gtod = new[]
            {
                new[] { (ulong)(ns0 / 1_000_000_000), (ulong)((ns0 % 1_000_000_000) / 1000) },
                new[] { (ulong)(ns1 / 1_000_000_000), (ulong)((ns1 % 1_000_000_000) / 1000) },
            };
            uint[] words =
            [
                arc4[0], arc4[1], arc4[2],
                (uint)gtod[0][0], (uint)(gtod[0][0] >> 32), (uint)gtod[0][1],
                (uint)gtod[1][0], (uint)(gtod[1][0] >> 32), (uint)gtod[1][1],
            ];
            uint acc = 0x811C9DC5;
            unchecked
            {
                for (var idx = 0; idx < words.Length; idx++)
                {
                    acc ^= words[idx] + (uint)idx * 0x9E3779B9;
                    acc = acc * MtInitMult + 1;
                }
            }

            return acc;
        }

        private void Twist()
        {
            unchecked
            {
                for (var kk = 0; kk < MtN - MtM; kk++)
                {
                    var y = (_mt[kk] & MtUpperMask) | (_mt[kk + 1] & MtLowerMask);
                    var mag = (y & 1) != 0 ? MtMatrixA : 0u;
                    _mt[kk] = _mt[kk + MtM] ^ (y >> 1) ^ mag;
                }

                for (var kk = MtN - MtM; kk < MtN - 1; kk++)
                {
                    var y = (_mt[kk] & MtUpperMask) | (_mt[kk + 1] & MtLowerMask);
                    var mag = (y & 1) != 0 ? MtMatrixA : 0u;
                    _mt[kk] = _mt[kk - (MtN - MtM)] ^ (y >> 1) ^ mag;
                }

                var lastY = (_mt[MtN - 1] & MtUpperMask) | (_mt[0] & MtLowerMask);
                var lastMag = (lastY & 1) != 0 ? MtMatrixA : 0u;
                _mt[MtN - 1] = _mt[MtM - 1] ^ (lastY >> 1) ^ lastMag;
            }
        }

        private static uint Temper(uint y)
        {
            unchecked
            {
                y ^= y >> 11;
                y ^= (y << 7) & 0x9D2C5680;
                y ^= (y << 15) & 0xEFC60000;
                y ^= y >> 18;
                return y;
            }
        }

        internal ulong NextMovieId()
        {
            var output = new byte[8];
            var pos = 7;
            while (pos >= 0)
            {
                Twist();
                if (_mti >= MtN)
                {
                    _mti = 0;
                }

                var w = Temper(_mt[_mti]);
                _mti++;
                for (var shift = 0u; shift < 32; shift += 8)
                {
                    var b = (byte)(((w >> (int)shift) & 0xFF) ^ MovieIdXor);
                    if (b == 0)
                    {
                        continue;
                    }

                    output[pos] = b;
                    pos--;
                    if (pos < 0)
                    {
                        break;
                    }
                }
            }

            return BinaryPrimitives.ReadUInt64BigEndian(output);
        }
    }
}
