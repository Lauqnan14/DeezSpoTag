// Ported from amcore-hiro-go v1.2.0 fairplay/spc.go.
// SyngUp/amcore-hiro-go commit b7345e4325ddd281b621d4f9f2cde5058dc361b0.
// Modified 2026-12-12: translated from Go to C#. Upstream is licensed under
// the GNU AGPL v3; see LICENSE.amcore-hiro-go.txt in this directory.

using System.Text;

namespace DeezSpoTag.Services.Download.Apple.FairPlay;

/// <summary>SPC v2 generation request. Only CertDer and KeyUri are required.</summary>
public sealed class AppleFairPlaySpcRequest
{
    public required byte[] CertDer { get; init; }
    public required string KeyUri { get; init; }
    public ulong AdamId { get; init; }
    public ulong MovieId { get; init; }
    public uint Now { get; init; }
    public byte[]? Spck { get; init; }
    public byte[]? DataIv { get; init; }
    public string? Config { get; init; }

    // Optional overrides for deterministic builds/tests.
    public byte[]? R2 { get; init; }
    public byte[]? Sk { get; init; }
    public byte[]? Hu { get; init; }
    public byte[]? R1 { get; init; }
    public byte[]? R1Iv { get; init; }
    public byte[]? SessionKeyR1 { get; init; }
    public byte[]? SessionKeyR1Integrity { get; init; }
    public byte[]? ExtDeviceAuthBody { get; init; }
    public byte[]? ExtNonce16 { get; init; }
    public byte[]? ExtTail32 { get; init; }
    public Func<int, byte[]>? RandomFill { get; init; }
}

/// <summary>Session materials needed to unwrap the CKC matching an SPC.</summary>
public sealed record AppleFairPlaySpcMaterials(
    byte[] Spck,
    byte[] DataIv,
    byte[] AntiReplaySeed,
    byte[] R2,
    byte[] DaSk,
    byte[] Sk,
    byte[] Hu,
    byte[] R1,
    byte[] R1Integrity,
    string AssetId,
    string MediaPlaybackHex);

/// <summary>Finished, self-verified SPC v2 message and its key materials.</summary>
public sealed record AppleFairPlaySpcArtifact(byte[] Data, byte[] Tllv, AppleFairPlaySpcMaterials Materials);

public static class AppleFairPlaySpc
{
    /// <summary>
    /// Generates a complete, self-verified SPC v2 message and extracts the
    /// session materials required to unwrap the matching CKC.
    /// </summary>
    public static AppleFairPlaySpcArtifact BuildSpc(AppleFairPlaySpcRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (string.IsNullOrEmpty(request.KeyUri))
        {
            throw new ArgumentException("kotone: key_uri must not be empty", nameof(request.KeyUri));
        }

        if (request.CertDer is null || request.CertDer.Length == 0)
        {
            throw new ArgumentException("kotone: cert_der must not be empty", nameof(request.CertDer));
        }

        var fill = request.RandomFill;
        byte[] Fill(int count) => AppleFairPlayFields.FillRandom(fill, count);

        var r2 = request.R2 ?? Fill(21);
        if (r2.Length != 21)
        {
            throw new ArgumentException($"kotone: r2 must be 21 bytes, got {r2.Length}", nameof(request.R2));
        }

        byte[] sessionKeyR1;
        byte[] r1Integrity;
        if (request.SessionKeyR1 is not null)
        {
            sessionKeyR1 = request.SessionKeyR1;
            if (sessionKeyR1.Length != 112)
            {
                throw new ArgumentException(
                    $"kotone: session_key_r1 must be 112 bytes, got {sessionKeyR1.Length}",
                    nameof(request.SessionKeyR1));
            }

            if (request.SessionKeyR1Integrity is null)
            {
                var dask = AppleFairPlaySessionKey.DFunc(r2);
                var pt96 = AppleFairPlayCrypto.AesCbcDecrypt(dask, sessionKeyR1[..16], sessionKeyR1[16..112]);
                r1Integrity = pt96[80..96];
            }
            else
            {
                r1Integrity = request.SessionKeyR1Integrity;
            }
        }
        else
        {
            var hu = request.Hu;
            if (hu is null && !string.IsNullOrEmpty(request.Config))
            {
                hu = AppleFairPlaySessionKey.DeriveHuFromConfig(request.Config);
            }

            (sessionKeyR1, r1Integrity) = AppleFairPlaySessionKey.BuildSessionKeyR1(
                r2,
                new AppleFairPlaySessionKeyParams
                {
                    Sk = request.Sk,
                    Hu = hu,
                    R1 = request.R1,
                    Iv = request.R1Iv,
                    Integrity = request.SessionKeyR1Integrity,
                });
        }

        var r1Check = AppleFairPlaySessionKey.VerifySessionKeyR1(r2, sessionKeyR1, r1Integrity);
        if (!r1Check.Valid)
        {
            throw new InvalidOperationException("kotone: SessionKeyR1 self-check failed");
        }

        var spck = request.Spck ?? Fill(AppleFairPlaySpcContainer.SpckLength);
        if (spck.Length != AppleFairPlaySpcContainer.SpckLength)
        {
            throw new ArgumentException(
                $"kotone: spck must be 16 bytes, got {spck.Length}", nameof(request.Spck));
        }

        var dataIv = request.DataIv ?? Fill(AppleFairPlaySpcContainer.DataIvLength);
        if (dataIv.Length != AppleFairPlaySpcContainer.DataIvLength)
        {
            throw new ArgumentException(
                $"kotone: data_iv must be 16 bytes, got {dataIv.Length}", nameof(request.DataIv));
        }

        var movieId = request.MovieId != 0 ? request.MovieId : AppleFairPlayMovieId.Generate();
        var now = request.Now != 0 ? request.Now : (uint)DateTimeOffset.UtcNow.ToUnixTimeSeconds();

        var ext80 = request.ExtDeviceAuthBody
            ?? AppleFairPlayFields.BuildExtDeviceAuthBody(request.CertDer, request.ExtNonce16, request.ExtTail32, fill);
        try
        {
            AppleFairPlayFields.VerifyExtDeviceAuthBody(ext80, request.CertDer);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException($"kotone: ExtDeviceAuthBlock self-check failed: {ex.Message}", ex);
        }

        var layout = AppleFairPlayFields.SampleDefaultLayout(request.KeyUri.Length, fill);
        var tllvBytes = AppleFairPlayTllv.BuildTllvStream(new AppleFairPlayTllvStreamParams
        {
            KeyUri = request.KeyUri,
            AdamId = request.AdamId,
            MovieId = movieId,
            Now = now,
            RandomFill = fill,
            Layout = layout,
            ExtDeviceAuthBody = ext80,
            SessionKeyR1Integrity = r1Integrity,
            SessionKeyR1 = sessionKeyR1,
            R2 = r2,
        });

        var spcBytes = AppleFairPlaySpcContainer.BuildContainer(tllvBytes, request.CertDer, spck, dataIv);
        var parsed = AppleFairPlaySpcContainer.ParseContainer(spcBytes, request.CertDer, spck);
        if (parsed.PlaintextTllv is null || !parsed.PlaintextTllv.AsSpan().SequenceEqual(tllvBytes))
        {
            throw new InvalidOperationException("kotone: SPC AES-128-CBC round-trip mismatch");
        }

        var materials = ParseSpcMaterials(spcBytes, spck);
        return new AppleFairPlaySpcArtifact(spcBytes, tllvBytes, materials);
    }

    private static AppleFairPlaySpcMaterials ParseSpcMaterials(byte[] spcBytes, byte[] spck)
    {
        if (spck.Length != AppleFairPlaySpcContainer.SpckLength)
        {
            throw new ArgumentException($"kotone: spck must be 16 bytes, got {spck.Length}", nameof(spck));
        }

        var parsed = AppleFairPlaySpcContainer.ParseContainer(spcBytes, [], spck);
        var blocks = AppleFairPlayTllv.ParseTllvStream(parsed.PlaintextTllv!);
        var semantic = new Dictionary<ulong, byte[]>();
        foreach (var block in blocks)
        {
            if (block.IsSemantic)
            {
                semantic[block.Tag] = block.Value;
            }
        }

        var antiReplay = semantic.GetValueOrDefault(AppleFairPlayTllv.TagAntiReplaySeed) ?? [];
        var skr1 = semantic.GetValueOrDefault(AppleFairPlayTllv.TagSessionKeyR1) ?? [];
        var r2 = semantic.GetValueOrDefault(AppleFairPlayTllv.TagR2) ?? [];
        var r1Int = semantic.GetValueOrDefault(AppleFairPlayTllv.TagSessionKeyR1Integrity) ?? [];
        if (antiReplay.Length != 16 || skr1.Length != 112 || r2.Length != 21 || r1Int.Length != 16)
        {
            throw new InvalidOperationException("kotone: SPC missing required session TLLVs");
        }

        var decoded = AppleFairPlaySessionKey.VerifySessionKeyR1(r2, skr1, r1Int);
        if (!decoded.Valid)
        {
            throw new InvalidOperationException("kotone: SessionKeyR1 integrity mismatch");
        }

        var assetId = semantic.TryGetValue(AppleFairPlayTllv.TagAssetId, out var assetBytes)
            ? Encoding.UTF8.GetString(assetBytes)
            : string.Empty;
        var mediaPlaybackHex = semantic.TryGetValue(AppleFairPlayTllv.TagMediaPlaybackState, out var mediaBytes)
            ? Convert.ToHexString(mediaBytes).ToLowerInvariant()
            : string.Empty;
        return new AppleFairPlaySpcMaterials(
            (byte[])spck.Clone(),
            parsed.DataIv,
            antiReplay,
            r2,
            decoded.DASk,
            decoded.Sk,
            decoded.Hu,
            decoded.R1,
            decoded.Integrity,
            assetId,
            mediaPlaybackHex);
    }
}
