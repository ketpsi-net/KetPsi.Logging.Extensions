using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

namespace OpenTelemetry;

/// <summary>
/// A strict decoder for the OTLP/HTTP protobuf requests the exporter sends, for assertions in tests. It fails on
/// truncated fields, unknown wire types and trailing bytes, so a size/write mismatch shows up as a decode error.
/// </summary>
internal static class OtlpTestDecoder
{
    internal sealed record Request(List<ResourceLogs> ResourceLogs)
    {
        public IEnumerable<ScopeLogs> AllScopeLogs => ResourceLogs.SelectMany(r => r.ScopeLogs);
        public IEnumerable<LogRecord> AllRecords => AllScopeLogs.SelectMany(s => s.Records);
    }

    internal sealed record ResourceLogs(Dictionary<string, string> ResourceAttributes, List<ScopeLogs> ScopeLogs);

    /// <param name="DiscardedRecords">Placeholders left by records whose encoding failed (ScopeLogs field 15, all zeros).</param>
    internal sealed record ScopeLogs(string ScopeName, string? ScopeVersion, List<LogRecord> Records, int DiscardedRecords = 0);

    internal sealed record LogRecord(
        ulong TimeUnixNano,
        ulong ObservedTimeUnixNano,
        int SeverityNumber,
        string? SeverityText,
        string? Body,
        List<(string Key, string Value)> Attributes,
        byte[]? TraceId,
        byte[]? SpanId,
        uint Flags,
        string? EventName)
    {
        public string? Attribute(string key) => Attributes.Where(a => a.Key == key).Select(a => a.Value).FirstOrDefault();
    }

    public static Request Decode(ReadOnlySpan<byte> body)
    {
        var resources = new List<ResourceLogs>();
        foreach (var f in Fields(body))
        {
            if (f.Number == 1) resources.Add(DecodeResourceLogs(f.Bytes));
            else throw new InvalidOperationException($"Unexpected ExportLogsServiceRequest field {f.Number}");
        }
        return new Request(resources);
    }

    private static ResourceLogs DecodeResourceLogs(byte[] bytes)
    {
        var attributes = new Dictionary<string, string>();
        var scopes = new List<ScopeLogs>();
        foreach (var f in Fields(bytes))
        {
            switch (f.Number)
            {
                case 1:
                    foreach (var r in Fields(f.Bytes))
                    {
                        if (r.Number != 1) continue; // Resource.attributes
                        var (k, v) = DecodeKeyValue(r.Bytes);
                        attributes[k] = v;
                    }
                    break;
                case 2:
                    scopes.Add(DecodeScopeLogs(f.Bytes));
                    break;
                case 3:
                    break; // schema_url
                default:
                    throw new InvalidOperationException($"Unexpected ResourceLogs field {f.Number}");
            }
        }
        return new ResourceLogs(attributes, scopes);
    }

    private static ScopeLogs DecodeScopeLogs(byte[] bytes)
    {
        string name = "";
        string? version = null;
        var records = new List<LogRecord>();
        int discarded = 0;
        foreach (var f in Fields(bytes))
        {
            switch (f.Number)
            {
                case 1:
                    foreach (var s in Fields(f.Bytes))
                    {
                        if (s.Number == 1) name = Utf8(s.Bytes);
                        else if (s.Number == 2) version = Utf8(s.Bytes);
                    }
                    break;
                case 2:
                    records.Add(DecodeLogRecord(f.Bytes));
                    break;
                case 3:
                    break; // schema_url
                case ZeroAllocOtlpLogger.DiscardedRecordFieldNumber:
                    if (f.WireType != 2 || f.Bytes.Any(b => b != 0))
                        throw new InvalidOperationException("A discarded-record placeholder must be a zero-filled length-delimited field");
                    discarded++;
                    break;
                default:
                    throw new InvalidOperationException($"Unexpected ScopeLogs field {f.Number}");
            }
        }
        return new ScopeLogs(name, version, records, discarded);
    }

    private static LogRecord DecodeLogRecord(byte[] bytes)
    {
        ulong time = 0, observed = 0;
        int severity = 0;
        uint flags = 0;
        string? severityText = null, body = null, eventName = null;
        byte[]? traceId = null, spanId = null;
        var attributes = new List<(string, string)>();

        foreach (var f in Fields(bytes))
        {
            switch (f.Number)
            {
                case 1: time = f.Value; break;
                case 11: observed = f.Value; break;
                case 2: severity = (int)f.Value; break;
                case 3: severityText = Utf8(f.Bytes); break;
                case 5: body = DecodeAnyValue(f.Bytes); break;
                case 6: attributes.Add(DecodeKeyValue(f.Bytes)); break;
                case 7: break; // dropped_attributes_count
                case 8: flags = (uint)f.Value; break;
                case 9: traceId = f.Bytes; break;
                case 10: spanId = f.Bytes; break;
                case 12: eventName = Utf8(f.Bytes); break;
                default: throw new InvalidOperationException($"Unexpected LogRecord field {f.Number}");
            }
        }

        return new LogRecord(time, observed, severity, severityText, body, attributes, traceId, spanId, flags, eventName);
    }

    private static (string Key, string Value) DecodeKeyValue(byte[] bytes)
    {
        string key = "";
        string value = "null";
        foreach (var f in Fields(bytes))
        {
            if (f.Number == 1) key = Utf8(f.Bytes);
            else if (f.Number == 2) value = DecodeAnyValue(f.Bytes);
            else throw new InvalidOperationException($"Unexpected KeyValue field {f.Number}");
        }
        return (key, value);
    }

    /// <summary>
    /// Compact notation: a string is returned as-is, i:5 int, d:1.5 double, true/false bool, [a,b] array,
    /// {k:v} kvlist, null for an empty AnyValue.
    /// </summary>
    public static string DecodeAnyValue(byte[] bytes)
    {
        var fields = Fields(bytes).ToList();
        if (fields.Count == 0) return "null";
        if (fields.Count > 1) throw new InvalidOperationException("AnyValue with more than one value field");

        var f = fields[0];
        return f.Number switch
        {
            1 => Utf8(f.Bytes),
            2 => f.Value != 0 ? "true" : "false",
            3 => "i:" + ((long)f.Value).ToString(CultureInfo.InvariantCulture),
            4 => "d:" + BitConverter.UInt64BitsToDouble(f.Value).ToString("R", CultureInfo.InvariantCulture),
            5 => "[" + string.Join(",", Fields(f.Bytes).Select(v => DecodeAnyValue(v.Bytes))) + "]",
            6 => "{" + string.Join(",", Fields(f.Bytes).Select(kv => { var (k, v) = DecodeKeyValue(kv.Bytes); return k + ":" + v; })) + "}",
            7 => "bytes:" + Convert.ToHexString(f.Bytes),
            _ => throw new InvalidOperationException($"Unexpected AnyValue field {f.Number}"),
        };
    }

    private static string Utf8(byte[] bytes) => Encoding.UTF8.GetString(bytes);

    internal readonly record struct Field(int Number, int WireType, ulong Value, byte[] Bytes);

    public static List<Field> Fields(ReadOnlySpan<byte> data)
    {
        var fields = new List<Field>();
        int pos = 0;
        while (pos < data.Length)
        {
            ulong tag = ReadVarInt(data, ref pos);
            int number = (int)(tag >> 3);
            int wire = (int)(tag & 7);
            if (number == 0) throw new InvalidOperationException($"Field number 0 at offset {pos}");

            switch (wire)
            {
                case 0:
                    fields.Add(new Field(number, wire, ReadVarInt(data, ref pos), []));
                    break;
                case 1:
                    if (pos + 8 > data.Length) throw new InvalidOperationException("Truncated fixed64");
                    fields.Add(new Field(number, wire, BitConverter.ToUInt64(data.Slice(pos, 8)), []));
                    pos += 8;
                    break;
                case 2:
                    int length = checked((int)ReadVarInt(data, ref pos));
                    if (length < 0 || pos + length > data.Length) throw new InvalidOperationException("Truncated length-delimited field");
                    fields.Add(new Field(number, wire, 0, data.Slice(pos, length).ToArray()));
                    pos += length;
                    break;
                case 5:
                    if (pos + 4 > data.Length) throw new InvalidOperationException("Truncated fixed32");
                    fields.Add(new Field(number, wire, BitConverter.ToUInt32(data.Slice(pos, 4)), []));
                    pos += 4;
                    break;
                default:
                    throw new InvalidOperationException($"Unsupported wire type {wire} for field {number}");
            }
        }
        return fields;
    }

    private static ulong ReadVarInt(ReadOnlySpan<byte> data, ref int pos)
    {
        ulong value = 0;
        for (int shift = 0; shift < 64; shift += 7)
        {
            if (pos >= data.Length) throw new InvalidOperationException("Truncated varint");
            byte b = data[pos++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value;
        }
        throw new InvalidOperationException("Varint longer than 10 bytes");
    }
}
