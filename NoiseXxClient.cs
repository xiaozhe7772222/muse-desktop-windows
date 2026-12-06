using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MuseDesktop;

/// <summary>
/// Pure .NET 8 RFC 7748 X25519 + Noise_XX_25519_AESGCM_SHA256 + chunked NoiseFrame transport
/// matching Meta Muse's wss://hatch.metaaivm.com/v1/noise protocol.
/// </summary>
public static class X25519
{
    private static readonly BigInteger P = (BigInteger.One << 255) - 19;
    private static readonly BigInteger A24 = 121665;
    private static readonly byte[] BasePoint = CreateBasePoint();

    private static byte[] CreateBasePoint()
    {
        var b = new byte[32];
        b[0] = 9;
        return b;
    }

    public static (byte[] PrivateKey, byte[] PublicKey) GenerateKeyPair()
    {
        byte[] priv = RandomNumberGenerator.GetBytes(32);
        byte[] pub = ScalarMult(priv, BasePoint);
        return (priv, pub);
    }

    public static byte[] PublicFromPrivate(byte[] privateKey) => ScalarMult(privateKey, BasePoint);

    public static byte[] ScalarMult(ReadOnlySpan<byte> scalar, ReadOnlySpan<byte> uCoord)
    {
        if (scalar.Length != 32 || uCoord.Length != 32)
        {
            throw new ArgumentException("X25519 keys must be 32 bytes.");
        }

        byte[] kBytes = scalar.ToArray();
        kBytes[0] &= 248;
        kBytes[31] &= 127;
        kBytes[31] |= 64;

        byte[] uBytes = uCoord.ToArray();
        uBytes[31] &= 127;

        var k = new BigInteger(kBytes, isUnsigned: true, isBigEndian: false);
        var x1 = new BigInteger(uBytes, isUnsigned: true, isBigEndian: false) % P;
        var x2 = BigInteger.One;
        var z2 = BigInteger.Zero;
        var x3 = x1;
        var z3 = BigInteger.One;
        bool swap = false;

        for (int t = 254; t >= 0; t--)
        {
            bool kt = ((k >> t) & BigInteger.One) != BigInteger.Zero;
            swap ^= kt;
            if (swap)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }
            swap = kt;

            var A = Mod(x2 + z2);
            var AA = Mod(A * A);
            var B = Mod(x2 - z2);
            var BB = Mod(B * B);
            var E = Mod(AA - BB);
            var C = Mod(x3 + z3);
            var D = Mod(x3 - z3);
            var DA = Mod(D * A);
            var CB = Mod(C * B);
            x3 = Mod((DA + CB) * (DA + CB));
            z3 = Mod(x1 * Mod((DA - CB) * (DA - CB)));
            x2 = Mod(AA * BB);
            z2 = Mod(E * Mod(AA + A24 * E));
        }

        if (swap)
        {
            (x2, x3) = (x3, x2);
            (z2, z3) = (z3, z2);
        }

        var z2Inv = BigInteger.ModPow(z2, P - 2, P);
        var res = Mod(x2 * z2Inv);
        byte[] raw = res.ToByteArray(isUnsigned: true, isBigEndian: false);
        byte[] output = new byte[32];
        Array.Copy(raw, 0, output, 0, Math.Min(32, raw.Length));
        return output;
    }

    private static BigInteger Mod(BigInteger v)
    {
        var r = v % P;
        return r.Sign < 0 ? r + P : r;
    }
}

public sealed class NoiseCipherState : IDisposable
{
    private const int TagSize = 16;
    private readonly object _lock = new();
    private AesGcm? _aes;
    private ulong _nonce;
    private bool _poisoned;

    public bool HasKey => _aes is not null;

    public void InitializeKey(ReadOnlySpan<byte> key)
    {
        lock (_lock)
        {
            if (_poisoned) throw new InvalidOperationException("NoiseCipherState poisoned.");
            _aes?.Dispose();
            _aes = new AesGcm(key, TagSize);
            _nonce = 0;
        }
    }

    public byte[] EncryptWithAd(ReadOnlySpan<byte> ad, ReadOnlySpan<byte> plaintext)
    {
        lock (_lock)
        {
            if (_poisoned) throw new InvalidOperationException("NoiseCipherState poisoned.");
            if (_aes is null) return plaintext.ToArray();
            if (_nonce >= (1UL << 53) - 1)
            {
                _poisoned = true;
                throw new InvalidOperationException("Noise nonce exhausted.");
            }

            Span<byte> iv = stackalloc byte[12];
            iv[..4].Clear();
            BinaryPrimitives.WriteUInt64BigEndian(iv[4..], _nonce++);

            byte[] output = new byte[plaintext.Length + TagSize];
            try
            {
                _aes.Encrypt(
                    iv,
                    plaintext,
                    output.AsSpan(0, plaintext.Length),
                    output.AsSpan(plaintext.Length, TagSize),
                    ad);
                return output;
            }
            catch
            {
                _poisoned = true;
                throw;
            }
        }
    }

    public byte[] DecryptWithAd(ReadOnlySpan<byte> ad, ReadOnlySpan<byte> ciphertextAndTag)
    {
        lock (_lock)
        {
            if (_poisoned) throw new InvalidOperationException("NoiseCipherState poisoned.");
            if (_aes is null) return ciphertextAndTag.ToArray();
            if (ciphertextAndTag.Length < TagSize)
            {
                _poisoned = true;
                throw new CryptographicException("Ciphertext shorter than 16-byte GCM tag.");
            }
            if (_nonce >= (1UL << 53) - 1)
            {
                _poisoned = true;
                throw new InvalidOperationException("Noise nonce exhausted.");
            }

            Span<byte> iv = stackalloc byte[12];
            iv[..4].Clear();
            BinaryPrimitives.WriteUInt64BigEndian(iv[4..], _nonce++);

            int plainLen = ciphertextAndTag.Length - TagSize;
            byte[] plain = new byte[plainLen];
            try
            {
                _aes.Decrypt(
                    iv,
                    ciphertextAndTag[..plainLen],
                    ciphertextAndTag[plainLen..],
                    plain,
                    ad);
                return plain;
            }
            catch
            {
                _poisoned = true;
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _aes?.Dispose();
            _aes = null;
        }
    }
}

public sealed class NoiseSymmetricState : IDisposable
{
    private static readonly byte[] ProtocolName = Encoding.ASCII.GetBytes("Noise_XX_25519_AESGCM_SHA256");

    private byte[] _h = new byte[32];
    private byte[] _ck = new byte[32];
    private NoiseCipherState _cipher = new();

    public NoiseSymmetricState()
    {
        Array.Copy(ProtocolName, _h, Math.Min(32, ProtocolName.Length));
        Array.Copy(_h, _ck, 32);
        MixHash(ReadOnlySpan<byte>.Empty);
    }

    public byte[] HandshakeHash => (byte[])_h.Clone();

    public void MixHash(ReadOnlySpan<byte> data)
    {
        byte[] buf = new byte[_h.Length + data.Length];
        _h.CopyTo(buf, 0);
        data.CopyTo(buf.AsSpan(_h.Length));
        _h = SHA256.HashData(buf);
    }

    public void MixKey(ReadOnlySpan<byte> inputKeyMaterial)
    {
        var (nextCk, tempK) = Hkdf2(_ck, inputKeyMaterial);
        _ck = nextCk;
        _cipher.Dispose();
        _cipher = new NoiseCipherState();
        _cipher.InitializeKey(tempK);
        CryptographicOperations.ZeroMemory(tempK);
    }

    public byte[] EncryptAndHash(ReadOnlySpan<byte> plaintext)
    {
        byte[] ciphertext = _cipher.EncryptWithAd(_h, plaintext);
        MixHash(ciphertext);
        return ciphertext;
    }

    public byte[] DecryptAndHash(ReadOnlySpan<byte> ciphertext)
    {
        byte[] plaintext = _cipher.DecryptWithAd(_h, ciphertext);
        MixHash(ciphertext);
        return plaintext;
    }

    public (NoiseCipherState C1, NoiseCipherState C2) Split()
    {
        var (k1, k2) = Hkdf2(_ck, ReadOnlySpan<byte>.Empty);
        var c1 = new NoiseCipherState();
        var c2 = new NoiseCipherState();
        c1.InitializeKey(k1);
        c2.InitializeKey(k2);
        CryptographicOperations.ZeroMemory(k1);
        CryptographicOperations.ZeroMemory(k2);
        return (c1, c2);
    }

    internal static (byte[] Out1, byte[] Out2) Hkdf2(ReadOnlySpan<byte> chainingKey, ReadOnlySpan<byte> data)
    {
        byte[] tempKey = HMACSHA256.HashData(chainingKey, data);
        byte[] one = HMACSHA256.HashData(tempKey, new byte[] { 0x01 });
        byte[] twoInput = new byte[one.Length + 1];
        one.CopyTo(twoInput, 0);
        twoInput[^1] = 0x02;
        byte[] two = HMACSHA256.HashData(tempKey, twoInput);
        CryptographicOperations.ZeroMemory(tempKey);
        return (one, two);
    }

    public void Dispose()
    {
        _cipher.Dispose();
        CryptographicOperations.ZeroMemory(_ck);
        CryptographicOperations.ZeroMemory(_h);
    }
}

/// <summary>
/// Initiator &amp; responder state machine for Noise_XX_25519_AESGCM_SHA256.
/// </summary>
public sealed class NoiseXxHandshake : IDisposable
{
    private readonly NoiseSymmetricState _sym = new();
    private readonly bool _initiator;
    private byte[]? _ePriv;
    private byte[]? _ePub;
    private byte[]? _sPriv;
    private byte[]? _sPub;
    private byte[]? _re;
    private byte[]? _rs;
    private int _step;

    public NoiseXxHandshake(bool initiator = true)
    {
        _initiator = initiator;
    }

    public byte[]? RemoteStaticPublicKey => _rs is null ? null : (byte[])_rs.Clone();
    public byte[] HandshakeHash => _sym.HandshakeHash;

    // -> e [, payload]
    public byte[] WriteMessage1(ReadOnlySpan<byte> payload = default)
    {
        if (!_initiator || _step != 0) throw new InvalidOperationException("Invalid Noise XX phase for WriteMessage1.");
        (_ePriv, _ePub) = X25519.GenerateKeyPair();
        _sym.MixHash(_ePub);
        byte[] enc = _sym.EncryptAndHash(payload);
        _step = 1;
        return Concat(_ePub, enc);
    }

    // Responder reads msg1
    public byte[] ReadMessage1(ReadOnlySpan<byte> msg1)
    {
        if (_initiator || _step != 0 || msg1.Length < 32) throw new InvalidOperationException("Invalid Noise XX msg1.");
        _re = msg1[..32].ToArray();
        _sym.MixHash(_re);
        byte[] payload = _sym.DecryptAndHash(msg1[32..]);
        _step = 1;
        return payload;
    }

    // Responder writes msg2: <- e, ee, s, es [, payload]
    public byte[] WriteMessage2(ReadOnlySpan<byte> payload = default)
    {
        if (_initiator || _step != 1) throw new InvalidOperationException("Invalid Noise XX phase for WriteMessage2.");
        (_ePriv, _ePub) = X25519.GenerateKeyPair();
        (_sPriv, _sPub) = X25519.GenerateKeyPair();

        _sym.MixHash(_ePub);
        byte[] ee = X25519.ScalarMult(_ePriv, _re!);
        _sym.MixKey(ee);
        CryptographicOperations.ZeroMemory(ee);

        byte[] encS = _sym.EncryptAndHash(_sPub);
        byte[] es = X25519.ScalarMult(_sPriv, _re!);
        _sym.MixKey(es);
        CryptographicOperations.ZeroMemory(es);

        byte[] encPayload = _sym.EncryptAndHash(payload);
        _step = 2;
        return Concat(_ePub, encS, encPayload);
    }

    // Initiator reads msg2: <- e, ee, s, es [, payload]
    public byte[] ReadMessage2(ReadOnlySpan<byte> msg2)
    {
        if (!_initiator || _step != 1 || msg2.Length < 96)
        {
            throw new InvalidDataException($"NoiseXX message 2 invalid or too short ({msg2.Length} bytes).");
        }
        _re = msg2[..32].ToArray();
        _sym.MixHash(_re);
        byte[] ee = X25519.ScalarMult(_ePriv!, _re);
        _sym.MixKey(ee);
        CryptographicOperations.ZeroMemory(ee);

        _rs = _sym.DecryptAndHash(msg2.Slice(32, 48));
        byte[] es = X25519.ScalarMult(_ePriv!, _rs);
        _sym.MixKey(es);
        CryptographicOperations.ZeroMemory(es);

        byte[] payload = _sym.DecryptAndHash(msg2[80..]);
        _step = 2;
        return payload;
    }

    // Initiator writes msg3: -> s, se [, payload]
    public byte[] WriteMessage3(ReadOnlySpan<byte> payload = default)
    {
        if (!_initiator || _step != 2) throw new InvalidOperationException("Invalid Noise XX phase for WriteMessage3.");
        (_sPriv, _sPub) = X25519.GenerateKeyPair();
        byte[] encS = _sym.EncryptAndHash(_sPub);
        byte[] se = X25519.ScalarMult(_sPriv, _re!);
        _sym.MixKey(se);
        CryptographicOperations.ZeroMemory(se);

        byte[] encPayload = _sym.EncryptAndHash(payload);
        _step = 3;
        return Concat(encS, encPayload);
    }

    // Responder reads msg3: -> s, se [, payload]
    public byte[] ReadMessage3(ReadOnlySpan<byte> msg3)
    {
        if (_initiator || _step != 2 || msg3.Length < 48) throw new InvalidDataException("NoiseXX message 3 invalid.");
        _rs = _sym.DecryptAndHash(msg3[..48]);
        byte[] se = X25519.ScalarMult(_ePriv!, _rs);
        _sym.MixKey(se);
        CryptographicOperations.ZeroMemory(se);

        byte[] payload = _sym.DecryptAndHash(msg3[48..]);
        _step = 3;
        return payload;
    }

    public (NoiseCipherState SendCipher, NoiseCipherState RecvCipher) Split()
    {
        if (_step != 3) throw new InvalidOperationException("Handshake not complete.");
        var (c1, c2) = _sym.Split();
        _step = 4;
        return _initiator ? (c1, c2) : (c2, c1);
    }

    private static byte[] Concat(params byte[][] arrays)
    {
        int total = 0;
        foreach (var a in arrays) total += a.Length;
        byte[] res = new byte[total];
        int offset = 0;
        foreach (var a in arrays)
        {
            Array.Copy(a, 0, res, offset, a.Length);
            offset += a.Length;
        }
        return res;
    }

    public void Dispose()
    {
        _sym.Dispose();
        if (_ePriv is not null) CryptographicOperations.ZeroMemory(_ePriv);
        if (_sPriv is not null) CryptographicOperations.ZeroMemory(_sPriv);
    }
}

/// <summary>
/// Encrypts and decrypts chunked hatch.noise.NoiseFrame / ServiceRequest / ServiceResponse payloads.
/// </summary>
public sealed class NoiseTransport : IDisposable
{
    private const int MaxChunkPayloadBytes = 48 * 1024;
    private readonly NoiseCipherState _send;
    private readonly NoiseCipherState _recv;
    private readonly Dictionary<long, SortedDictionary<int, byte[]>> _pending = new();
    private readonly Dictionary<long, int> _totals = new();
    private long _nextChunkId = 1;
    private long _nextStreamId = 1;

    public NoiseTransport(NoiseCipherState sendCipher, NoiseCipherState recvCipher)
    {
        _send = sendCipher;
        _recv = recvCipher;
    }

    public (long StreamId, List<byte[]> EncryptedPackets) EncryptHttpRequest(
        HatchServiceType service,
        HatchApplicationRequest request)
    {
        long streamId = AllocateStreamId();
        return (streamId, EncryptHttpRequest(service, streamId, request));
    }

    /// <summary>
    /// Reserves the next stream id. Callers that interleave several requests must allocate,
    /// encrypt and send under one lock so stream ids and AES-GCM nonces reach the wire in order.
    /// </summary>
    public long AllocateStreamId() => System.Threading.Interlocked.Increment(ref _nextStreamId);

    public List<byte[]> EncryptHttpRequest(HatchServiceType service, long streamId, HatchApplicationRequest request)
    {
        byte[] frameBytes = HatchProto.EncodeServiceFrameRequest(streamId, request);
        return ChunkAndEncrypt(HatchProto.EncodeServiceRequest(service, frameBytes));
    }

    /// <summary>Encrypts one BodyChunk continuing a request sent with EndBody = false.</summary>
    public List<byte[]> EncryptBodyChunk(HatchServiceType service, long streamId, ReadOnlySpan<byte> data, bool endBody)
    {
        byte[] frameBytes = HatchProto.EncodeServiceFrameBodyChunk(streamId, data, endBody);
        return ChunkAndEncrypt(HatchProto.EncodeServiceRequest(service, frameBytes));
    }

    /// <summary>Encrypts a Reset (CANCELLED) for one client stream.</summary>
    public List<byte[]> EncryptReset(HatchServiceType service, long streamId, string reason)
    {
        byte[] frameBytes = HatchProto.EncodeServiceFrameReset(streamId, HatchResetCode.Cancelled, reason);
        return ChunkAndEncrypt(HatchProto.EncodeServiceRequest(service, frameBytes));
    }

    public List<byte[]> EncryptServiceResponse(long streamId, HatchApplicationResponse response)
    {
        byte[] frameBytes = HatchProto.EncodeServiceFrameResponse(streamId, response);
        byte[] envelopeBytes = HatchProto.EncodeServiceResponse(frameBytes);
        return ChunkAndEncrypt(envelopeBytes);
    }

    /// <summary>Gateway-direction BodyChunk continuing a response; used when a test plays the gateway.</summary>
    public List<byte[]> EncryptServiceBodyChunk(long streamId, ReadOnlySpan<byte> data, bool endBody)
    {
        byte[] frameBytes = HatchProto.EncodeServiceFrameBodyChunk(streamId, data, endBody);
        return ChunkAndEncrypt(HatchProto.EncodeServiceResponse(frameBytes));
    }

    private List<byte[]> ChunkAndEncrypt(byte[] envelopeBytes)
    {
        long chunkId = System.Threading.Interlocked.Increment(ref _nextChunkId);
        int totalChunks = Math.Max(1, (envelopeBytes.Length + MaxChunkPayloadBytes - 1) / MaxChunkPayloadBytes);
        var packets = new List<byte[]>(totalChunks);
        for (int i = 0; i < totalChunks; i++)
        {
            int offset = i * MaxChunkPayloadBytes;
            int len = Math.Min(MaxChunkPayloadBytes, envelopeBytes.Length - offset);
            byte[] slice = envelopeBytes.AsSpan(offset, len).ToArray();
            byte[] nf = HatchProto.EncodeNoiseFrame(new HatchNoiseFrame(chunkId, i, totalChunks, slice));
            packets.Add(_send.EncryptWithAd(ReadOnlySpan<byte>.Empty, nf));
        }
        return packets;
    }

    public DecodedServiceFrame? DecryptIncomingPacket(ReadOnlySpan<byte> packet, bool isServerEnvelope = true)
    {
        byte[] plain = _recv.DecryptWithAd(ReadOnlySpan<byte>.Empty, packet);
        var nf = HatchProto.DecodeNoiseFrame(plain);
        byte[]? assembled = AssembleChunk(nf);
        if (assembled is null) return null;

        var fields = HatchProto.DecodeFields(assembled);
        // ServiceResponse has payload at field 1; ServiceRequest has payload at field 2.
        byte[] serviceFrameBytes = isServerEnvelope
            ? HatchProto.FirstBytes(fields, 1)
            : HatchProto.FirstBytes(fields, 2);
        if (serviceFrameBytes.Length == 0) return null;

        return HatchProto.DecodeServiceFrame(serviceFrameBytes);
    }

    private byte[]? AssembleChunk(HatchNoiseFrame nf)
    {
        if (nf.TotalChunks <= 1) return nf.Payload;
        if (!_pending.TryGetValue(nf.ChunkId, out var map))
        {
            map = new SortedDictionary<int, byte[]>();
            _pending[nf.ChunkId] = map;
            _totals[nf.ChunkId] = nf.TotalChunks;
        }
        map[nf.ChunkIndex] = nf.Payload;
        if (map.Count < _totals[nf.ChunkId]) return null;

        using var ms = new MemoryStream();
        foreach (var kv in map)
        {
            ms.Write(kv.Value, 0, kv.Value.Length);
        }
        _pending.Remove(nf.ChunkId);
        _totals.Remove(nf.ChunkId);
        return ms.ToArray();
    }

    public void Dispose()
    {
        _send.Dispose();
        _recv.Dispose();
    }
}
