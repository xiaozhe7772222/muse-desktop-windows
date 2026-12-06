using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace MuseDesktop;

public enum HatchServiceType
{
    Daemon = 0,
    Sentinel = 1,
    Vault = 2,
    Authd = 3,
    SshAccess = 4,
    Yolk = 5,
}

public enum HatchResetCode
{
    Unspecified = 0,
    Cancelled = 1,
    Timeout = 2,
    ProtocolError = 3,
    RefusedStream = 4,
    InternalError = 5,
    ServiceUnavailable = 6,
}

public sealed record HatchHeader(string Key, string Value);

public sealed record HatchNoiseFrame(long ChunkId, int ChunkIndex, int TotalChunks, byte[] Payload);

public sealed record HatchApplicationRequest(
    string Verb,
    string Path,
    IReadOnlyList<HatchHeader> Headers,
    byte[] Body,
    bool EndBody = true);

public sealed record HatchApplicationResponse(
    int Status,
    IReadOnlyList<HatchHeader> Headers,
    byte[] Body,
    bool EndBody);

public sealed record HatchBodyChunk(byte[] Data, bool EndBody);

public sealed record HatchReset(HatchResetCode Code, string Reason);

public sealed record DecodedServiceFrame(
    long StreamId,
    HatchApplicationRequest? Request,
    HatchApplicationResponse? Response,
    HatchBodyChunk? BodyChunk,
    HatchReset? Reset);

/// <summary>
/// Minimal, zero-dependency Protobuf wire codec for hatch.noise (noise_envelope.proto).
/// </summary>
public static class HatchProto
{
    public static void WriteVarint(Stream s, ulong value)
    {
        while (value > 0x7FUL)
        {
            s.WriteByte((byte)((value & 0x7FUL) | 0x80UL));
            value >>= 7;
        }
        s.WriteByte((byte)value);
    }

    public static void WriteVarintField(Stream s, int fieldNumber, long value)
    {
        WriteVarint(s, (ulong)((fieldNumber << 3) | 0));
        WriteVarint(s, unchecked((ulong)value));
    }

    public static void WriteBoolField(Stream s, int fieldNumber, bool value)
    {
        if (!value) return;
        WriteVarintField(s, fieldNumber, 1);
    }

    public static void WriteBytesField(Stream s, int fieldNumber, byte[]? value)
    {
        if (value is null || value.Length == 0) return;
        WriteVarint(s, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(s, (ulong)value.Length);
        s.Write(value, 0, value.Length);
    }

    public static void WriteStringField(Stream s, int fieldNumber, string? value)
    {
        if (string.IsNullOrEmpty(value)) return;
        WriteBytesField(s, fieldNumber, Encoding.UTF8.GetBytes(value));
    }

    public static ulong ReadVarint(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong result = 0;
        for (int shift = 0; shift < 70; shift += 7)
        {
            if (pos >= data.Length) throw new InvalidDataException("Truncated protobuf varint.");
            byte b = data[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return result;
        }
        throw new InvalidDataException("Oversized protobuf varint.");
    }

    public static Dictionary<int, List<object>> DecodeFields(ReadOnlySpan<byte> data)
    {
        var map = new Dictionary<int, List<object>>();
        int pos = 0;
        while (pos < data.Length)
        {
            ulong tag = ReadVarint(data, ref pos);
            int field = (int)(tag >> 3);
            int wireType = (int)(tag & 7);
            if (field <= 0) throw new InvalidDataException("Invalid protobuf field 0.");

            object val;
            switch (wireType)
            {
                case 0:
                    val = ReadVarint(data, ref pos);
                    break;
                case 2:
                    int len = checked((int)ReadVarint(data, ref pos));
                    if (len < 0 || len > data.Length - pos) throw new InvalidDataException("Truncated protobuf bytes.");
                    val = data.Slice(pos, len).ToArray();
                    pos += len;
                    break;
                case 1:
                    if (8 > data.Length - pos) throw new InvalidDataException("Truncated fixed64.");
                    val = data.Slice(pos, 8).ToArray();
                    pos += 8;
                    break;
                case 5:
                    if (4 > data.Length - pos) throw new InvalidDataException("Truncated fixed32.");
                    val = data.Slice(pos, 4).ToArray();
                    pos += 4;
                    break;
                default:
                    throw new InvalidDataException("Unsupported protobuf wire type: " + wireType);
            }

            if (!map.TryGetValue(field, out var list))
            {
                list = new List<object>();
                map[field] = list;
            }
            list.Add(val);
        }
        return map;
    }

    public static ulong FirstVarint(Dictionary<int, List<object>> fields, int field, ulong fallback = 0) =>
        fields.TryGetValue(field, out var list) && list[0] is ulong u ? u : fallback;

    public static byte[] FirstBytes(Dictionary<int, List<object>> fields, int field) =>
        fields.TryGetValue(field, out var list) && list[0] is byte[] b ? b : Array.Empty<byte>();

    public static string FirstString(Dictionary<int, List<object>> fields, int field)
    {
        var b = FirstBytes(fields, field);
        return b.Length == 0 ? "" : Encoding.UTF8.GetString(b);
    }

    public static byte[] EncodeNoiseFrame(HatchNoiseFrame frame)
    {
        using var ms = new MemoryStream();
        if (frame.ChunkId != 0) WriteVarintField(ms, 1, frame.ChunkId);
        if (frame.ChunkIndex != 0) WriteVarintField(ms, 2, frame.ChunkIndex);
        if (frame.TotalChunks != 0) WriteVarintField(ms, 3, frame.TotalChunks);
        WriteBytesField(ms, 4, frame.Payload);
        return ms.ToArray();
    }

    public static HatchNoiseFrame DecodeNoiseFrame(ReadOnlySpan<byte> data)
    {
        var f = DecodeFields(data);
        return new HatchNoiseFrame(
            unchecked((long)FirstVarint(f, 1)),
            checked((int)FirstVarint(f, 2)),
            checked((int)FirstVarint(f, 3)),
            FirstBytes(f, 4));
    }

    public static byte[] EncodeServiceRequest(HatchServiceType service, byte[] serviceFrameBytes)
    {
        using var ms = new MemoryStream();
        if (service != HatchServiceType.Daemon) WriteVarintField(ms, 1, (long)service);
        WriteBytesField(ms, 2, serviceFrameBytes);
        return ms.ToArray();
    }

    public static byte[] EncodeServiceResponse(byte[] serviceFrameBytes)
    {
        using var ms = new MemoryStream();
        WriteBytesField(ms, 1, serviceFrameBytes);
        return ms.ToArray();
    }

    public static byte[] EncodeServiceFrameRequest(long streamId, HatchApplicationRequest req)
    {
        byte[] reqBytes;
        using (var rms = new MemoryStream())
        {
            WriteStringField(rms, 1, req.Verb);
            WriteStringField(rms, 2, req.Path);
            foreach (var h in req.Headers)
            {
                using var hms = new MemoryStream();
                WriteStringField(hms, 1, h.Key);
                WriteStringField(hms, 2, h.Value);
                WriteBytesField(rms, 3, hms.ToArray());
            }
            WriteBytesField(rms, 4, req.Body);
            WriteBoolField(rms, 5, req.EndBody);
            reqBytes = rms.ToArray();
        }

        using var ms = new MemoryStream();
        WriteVarintField(ms, 1, streamId);
        WriteBytesField(ms, 2, reqBytes);
        return ms.ToArray();
    }

    /// <summary>
    /// ServiceFrame { 1: stream_id, 4: BodyChunk { 1: data, 2: end_body } } — continues a request
    /// whose ApplicationRequest was sent with end_body = false (streamed upload bodies).
    /// </summary>
    public static byte[] EncodeServiceFrameBodyChunk(long streamId, ReadOnlySpan<byte> data, bool endBody)
    {
        byte[] chunkBytes;
        using (var cms = new MemoryStream(data.Length + 16))
        {
            if (!data.IsEmpty) WriteLengthDelimited(cms, 1, data);
            WriteBoolField(cms, 2, endBody);
            chunkBytes = cms.ToArray();
        }

        using var ms = new MemoryStream(chunkBytes.Length + 16);
        WriteVarintField(ms, 1, streamId);
        // Written even when empty: the field marks which oneof case the frame carries.
        WriteLengthDelimited(ms, 4, chunkBytes);
        return ms.ToArray();
    }

    /// <summary>ServiceFrame { 1: stream_id, 5: Reset { 1: code, 2: reason } } — cancels one stream.</summary>
    public static byte[] EncodeServiceFrameReset(long streamId, HatchResetCode code, string? reason)
    {
        byte[] resetBytes;
        using (var rms = new MemoryStream())
        {
            if (code != HatchResetCode.Unspecified) WriteVarintField(rms, 1, (long)code);
            WriteStringField(rms, 2, reason);
            resetBytes = rms.ToArray();
        }

        using var ms = new MemoryStream();
        WriteVarintField(ms, 1, streamId);
        WriteLengthDelimited(ms, 5, resetBytes);
        return ms.ToArray();
    }

    private static void WriteLengthDelimited(Stream s, int fieldNumber, ReadOnlySpan<byte> value)
    {
        WriteVarint(s, (ulong)((fieldNumber << 3) | 2));
        WriteVarint(s, (ulong)value.Length);
        s.Write(value);
    }

    public static byte[] EncodeServiceFrameResponse(long streamId, HatchApplicationResponse resp)
    {
        byte[] respBytes;
        using (var rms = new MemoryStream())
        {
            if (resp.Status != 0) WriteVarintField(rms, 1, resp.Status);
            foreach (var h in resp.Headers)
            {
                using var hms = new MemoryStream();
                WriteStringField(hms, 1, h.Key);
                WriteStringField(hms, 2, h.Value);
                WriteBytesField(rms, 2, hms.ToArray());
            }
            WriteBytesField(rms, 3, resp.Body);
            WriteBoolField(rms, 4, resp.EndBody);
            respBytes = rms.ToArray();
        }

        using var ms = new MemoryStream();
        WriteVarintField(ms, 1, streamId);
        WriteBytesField(ms, 3, respBytes);
        return ms.ToArray();
    }

    public static DecodedServiceFrame DecodeServiceFrame(ReadOnlySpan<byte> data)
    {
        var f = DecodeFields(data);
        long streamId = unchecked((long)FirstVarint(f, 1));

        HatchApplicationRequest? req = null;
        if (f.ContainsKey(2))
        {
            var rf = DecodeFields(FirstBytes(f, 2));
            req = new HatchApplicationRequest(
                FirstString(rf, 1),
                FirstString(rf, 2),
                DecodeHeaders(rf, 3),
                FirstBytes(rf, 4),
                FirstVarint(rf, 5) != 0);
        }

        HatchApplicationResponse? resp = null;
        if (f.ContainsKey(3))
        {
            var rf = DecodeFields(FirstBytes(f, 3));
            resp = new HatchApplicationResponse(
                checked((int)FirstVarint(rf, 1)),
                DecodeHeaders(rf, 2),
                FirstBytes(rf, 3),
                FirstVarint(rf, 4) != 0);
        }

        HatchBodyChunk? chunk = null;
        if (f.ContainsKey(4))
        {
            var cf = DecodeFields(FirstBytes(f, 4));
            chunk = new HatchBodyChunk(
                FirstBytes(cf, 1),
                FirstVarint(cf, 2) != 0);
        }

        HatchReset? reset = null;
        if (f.ContainsKey(5))
        {
            var x = DecodeFields(FirstBytes(f, 5));
            reset = new HatchReset(
                (HatchResetCode)(int)FirstVarint(x, 1),
                FirstString(x, 2));
        }

        return new DecodedServiceFrame(streamId, req, resp, chunk, reset);
    }

    private static List<HatchHeader> DecodeHeaders(Dictionary<int, List<object>> parent, int field)
    {
        var headers = new List<HatchHeader>();
        if (!parent.TryGetValue(field, out var items)) return headers;
        foreach (var obj in items)
        {
            if (obj is byte[] hb)
            {
                var hf = DecodeFields(hb);
                headers.Add(new HatchHeader(FirstString(hf, 1), FirstString(hf, 2)));
            }
        }
        return headers;
    }
}
