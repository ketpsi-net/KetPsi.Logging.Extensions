using System.Text.Json;

namespace KetPsi.Extensions.Logging.OpenTelemetry.Internals;

/// <summary>
/// Expands a serialized JSON value into a single OTLP attribute with a structured <c>AnyValue</c>, for
/// <c>:json:indexed</c>. Backends then index each field with its own type instead of one JSON string:
/// <code>
/// user: { Aud: "api", Roles: ["admin", "ops"], Address: { City: "Tehran" } }
/// </code>
/// </summary>
/// <remarks>
/// <para>Mapping: object → <c>kvlist_value</c>, array → <c>array_value</c>, string → <c>string_value</c>,
/// integer → <c>int_value</c>, other number → <c>double_value</c>, true/false → <c>bool_value</c>. Nesting is
/// mapped recursively. A null object property is skipped; a null array element is written as an empty
/// <c>AnyValue</c>, so the other elements keep their positions. A root that is neither an object nor an array
/// is written as a string attribute holding the raw JSON.</para>
/// <para>The size pass and the write pass share <see cref="MeasureAnyValue"/>, so they agree byte for byte.
/// Strings and property names are copied as UTF-8 straight from the reader; only escaped tokens are unescaped,
/// into a per-thread scratch buffer.</para>
/// </remarks>
internal static class OtlpJsonIndexedExpander
{
    private const uint LogAttrField = 6;   // LogRecord.attributes

    private const uint KeyField = 1;       // KeyValue.key
    private const uint ValueField = 2;     // KeyValue.value
    private const uint ValuesField = 1;    // KeyValueList.values and ArrayValue.values

    private const uint AnyString = 1;      // AnyValue.string_value
    private const uint AnyBool = 2;        // AnyValue.bool_value
    private const uint AnyInt = 3;         // AnyValue.int_value
    private const uint AnyDouble = 4;      // AnyValue.double_value
    private const uint AnyArray = 5;       // AnyValue.array_value
    private const uint AnyKvList = 6;      // AnyValue.kvlist_value

    private const int MinScratchBytes = 256;

    [ThreadStatic]
    private static byte[]? t_unescapeScratch;

    public static int CalculateSizeFromJson(ReadOnlySpan<char> attributeName, ReadOnlySpan<byte> jsonUtf8)
    {
        if (jsonUtf8.IsEmpty) return 0;

        var reader = new Utf8JsonReader(jsonUtf8);
        if (!IsStructuredRoot(ref reader))
            return OtlpAttributeFormatter.CalculateStringSize(attributeName, jsonUtf8, LogAttrField);

        int anyPayload = MeasureAnyValue(ref reader);
        int kvPayload = KeyValuePayload(System.Text.Encoding.UTF8.GetByteCount(attributeName), anyPayload);
        return ProtobufMath.GetTagSize(LogAttrField) + ProtobufMath.GetVarIntSize((ulong)kvPayload) + kvPayload;
    }

    public static void WriteFromJson(ref ZeroAllocProtobufWriter writer, ReadOnlySpan<char> attributeName, ReadOnlySpan<byte> jsonUtf8)
    {
        if (jsonUtf8.IsEmpty) return;

        var reader = new Utf8JsonReader(jsonUtf8);
        if (!IsStructuredRoot(ref reader))
        {
            OtlpAttributeFormatter.WriteString(ref writer, attributeName, jsonUtf8, LogAttrField);
            return;
        }

        var probe = reader;
        int anyPayload = MeasureAnyValue(ref probe);
        int keyLength = System.Text.Encoding.UTF8.GetByteCount(attributeName);

        writer.WriteTag(LogAttrField, 2);
        writer.WriteVarInt((ulong)KeyValuePayload(keyLength, anyPayload));
        writer.WriteString(KeyField, attributeName, keyLength);
        writer.WriteTag(ValueField, 2);
        writer.WriteVarInt((ulong)anyPayload);
        WriteAnyValue(ref writer, ref reader);
    }

    private static bool IsStructuredRoot(ref Utf8JsonReader reader)
        => reader.Read() && reader.TokenType is JsonTokenType.StartObject or JsonTokenType.StartArray;

    // ------------------------------------------------------------------
    // Measure. Each method starts on the value's first token and leaves the reader on its last token.
    // ------------------------------------------------------------------

    /// <summary>Size of the <c>AnyValue</c> message for the value at the reader (without its own tag and length).</summary>
    private static int MeasureAnyValue(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                return LengthDelimited(GetUtf8(ref reader).Length);
            case JsonTokenType.Number:
                return reader.TryGetInt64(out long l) ? 1 + ProtobufMath.GetVarIntSize((ulong)l) : 1 + 8;
            case JsonTokenType.True:
            case JsonTokenType.False:
                return 2;
            case JsonTokenType.StartObject:
                return LengthDelimited(MeasureKvListValues(ref reader));
            case JsonTokenType.StartArray:
                return LengthDelimited(MeasureArrayValues(ref reader));
            default:
                return 0; // null: an empty AnyValue
        }
    }

    private static int MeasureKvListValues(ref Utf8JsonReader reader)
    {
        int total = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            int keyLength = GetUtf8(ref reader).Length;
            reader.Read();
            if (reader.TokenType == JsonTokenType.Null) continue;

            total += LengthDelimited(KeyValuePayload(keyLength, MeasureAnyValue(ref reader)));
        }
        return total;
    }

    private static int MeasureArrayValues(ref Utf8JsonReader reader)
    {
        int total = 0;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            total += LengthDelimited(MeasureAnyValue(ref reader));
        }
        return total;
    }

    private static int KeyValuePayload(int keyLength, int anyPayload)
        => LengthDelimited(keyLength) + LengthDelimited(anyPayload);

    /// <summary>A length-delimited field with a one-byte tag (every field number used here is below 16).</summary>
    private static int LengthDelimited(int payload)
        => 1 + ProtobufMath.GetVarIntSize((ulong)payload) + payload;

    // ------------------------------------------------------------------
    // Write. A container's size is measured on a copy of the reader just before its header is written.
    // ------------------------------------------------------------------

    /// <summary>Writes the fields of the <c>AnyValue</c> message for the value at the reader.</summary>
    private static void WriteAnyValue(ref ZeroAllocProtobufWriter writer, ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.String:
                writer.WriteBytes(AnyString, GetUtf8(ref reader));
                break;
            case JsonTokenType.Number:
                if (reader.TryGetInt64(out long l))
                {
                    writer.WriteTag(AnyInt, 0);
                    writer.WriteVarInt((ulong)l);
                }
                else
                {
                    writer.WriteTag(AnyDouble, 1);
                    writer.WriteFixed64(BitConverter.DoubleToUInt64Bits(reader.GetDouble()));
                }
                break;
            case JsonTokenType.True:
            case JsonTokenType.False:
                writer.WriteTag(AnyBool, 0);
                writer.WriteVarInt(reader.TokenType == JsonTokenType.True ? 1u : 0u);
                break;
            case JsonTokenType.StartObject:
            {
                var probe = reader;
                writer.WriteTag(AnyKvList, 2);
                writer.WriteVarInt((ulong)MeasureKvListValues(ref probe));
                WriteKvListValues(ref writer, ref reader);
                break;
            }
            case JsonTokenType.StartArray:
            {
                var probe = reader;
                writer.WriteTag(AnyArray, 2);
                writer.WriteVarInt((ulong)MeasureArrayValues(ref probe));
                WriteArrayValues(ref writer, ref reader);
                break;
            }
        }
    }

    private static void WriteKvListValues(ref ZeroAllocProtobufWriter writer, ref Utf8JsonReader reader)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var keyReader = reader;
            int keyLength = GetUtf8(ref reader).Length;
            reader.Read();
            if (reader.TokenType == JsonTokenType.Null) continue;

            var probe = reader;
            int anyPayload = MeasureAnyValue(ref probe);

            writer.WriteTag(ValuesField, 2);
            writer.WriteVarInt((ulong)KeyValuePayload(keyLength, anyPayload));
            // Measuring may have reused the scratch buffer, so fetch the key again.
            writer.WriteBytes(KeyField, GetUtf8(ref keyReader));
            writer.WriteTag(ValueField, 2);
            writer.WriteVarInt((ulong)anyPayload);
            WriteAnyValue(ref writer, ref reader);
        }
    }

    private static void WriteArrayValues(ref ZeroAllocProtobufWriter writer, ref Utf8JsonReader reader)
    {
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            var probe = reader;
            writer.WriteTag(ValuesField, 2);
            writer.WriteVarInt((ulong)MeasureAnyValue(ref probe));
            WriteAnyValue(ref writer, ref reader);
        }
    }

    /// <summary>
    /// The unescaped UTF-8 of the current string or property name. Valid until the next call on this thread.
    /// </summary>
    private static ReadOnlySpan<byte> GetUtf8(ref Utf8JsonReader reader)
    {
        // The input is one contiguous span, so the value is never split across a sequence.
        if (!reader.ValueIsEscaped) return reader.ValueSpan;

        // Unescaping only shortens the text, so the escaped length is enough.
        int maxLength = reader.ValueSpan.Length;
        var scratch = t_unescapeScratch;
        if (scratch is null || scratch.Length < maxLength)
            t_unescapeScratch = scratch = new byte[Math.Max(maxLength, MinScratchBytes)];

        int written = reader.CopyString(scratch);
        return scratch.AsSpan(0, written);
    }
}
