// Ported from amcore-hiro-go v1.2.0 account/parameters.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in the sibling FairPlay
// directory.

namespace DeezSpoTag.Services.Download.Apple.Account;

internal sealed record AppleSeedCipherParams(byte[] Key, byte[] Iv);

internal sealed record AppleSecondaryCipherParams(
    byte[] Key,
    byte[] Iv,
    byte[] Whitening,
    byte[][] OutputMaps)
{
    internal byte Apply(int index, byte value)
        => AppleAccountCryptoUtil.ApplyLinear(OutputMaps[index % 4], value);
}

internal sealed record AppleAdiStateParams(AppleSeedCipherParams SeedCipher);

internal sealed record AppleAdiStoreParams(
    AppleSeedCipherParams SeedCipher,
    AppleSecondaryCipherParams SecondaryCipher);

/// <summary>Cursor reader over upstream algorithm parameter blobs.</summary>
internal class AppleAccountParamReader(byte[] data)
{
    private int _cursor;

    internal int Cursor => _cursor;
    internal int Length => data.Length;

    internal byte ReadByte()
    {
        if (_cursor >= data.Length)
        {
            throw new InvalidOperationException("auth: truncated algorithm parameters");
        }

        return data[_cursor++];
    }

    internal byte[] Read(int count)
    {
        if (count > data.Length - _cursor)
        {
            throw new InvalidOperationException("auth: truncated algorithm parameters");
        }

        var slice = data[_cursor..(_cursor + count)];
        _cursor += count;
        return slice;
    }

    internal void Skip(int count) => Read(count);
}

internal static class AppleAccountParameters
{
    private static readonly Lazy<AppleAdiStateParams> StateParamsLazy = new(InitStateParams);
    private static readonly Lazy<AppleAdiStoreParams> StoreParamsLazy = new(InitStoreParams);

    internal static AppleAdiStateParams GetStateParams() => StateParamsLazy.Value;

    internal static AppleAdiStoreParams GetStoreParams() => StoreParamsLazy.Value;

    internal sealed class ParamReader(byte[] data) : AppleAccountParamReader(data)
    {
    }

    private static AppleAdiStateParams InitStateParams()
    {
        var reader = new ParamReader(AppleAccountTables.AdiParamStateData);
        // body_key (48) + schema (16 + 4 + 24 = 44) = 92 bytes
        reader.Skip(48 + 44);
        var key = reader.Read(16);
        var iv = reader.Read(16);
        return new AppleAdiStateParams(new AppleSeedCipherParams(key, iv));
    }

    private static AppleAdiStoreParams InitStoreParams()
    {
        var reader = new ParamReader(AppleAccountTables.AdiParamStoreData);
        var secondary = ReadSecondaryCipher(reader);
        return new AppleAdiStoreParams(GetStateParams().SeedCipher, secondary);
    }

    private static AppleSecondaryCipherParams ReadSecondaryCipher(ParamReader reader)
    {
        var key = reader.Read(16);
        var iv = reader.Read(16);
        var whitening = reader.Read(16);
        var outputMaps = new byte[4][];
        for (var i = 0; i < 4; i++)
        {
            outputMaps[i] = reader.Read(8);
        }

        return new AppleSecondaryCipherParams(key, iv, whitening, outputMaps);
    }
}
