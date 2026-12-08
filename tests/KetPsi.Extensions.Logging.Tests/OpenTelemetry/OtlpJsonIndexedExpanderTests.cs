using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

using KetPsi.Extensions.Logging.OpenTelemetry.Internals;

using Microsoft.Extensions.Logging;

namespace OpenTelemetry;

public class OtlpJsonIndexedExpanderTests
{
    // ------------------------------------------------------------------
    // Helpers: encode with the expander, then decode the attribute into a compact notation:
    // {key:value,...} kvlist, [a,b] array, "s" string, i:5 int, d:1.5 double, true/false bool, null empty AnyValue.
    // ------------------------------------------------------------------

    private static byte[] Encode(string name, string json)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        int size = OtlpJsonIndexedExpander.CalculateSizeFromJson(name, utf8);

        var buffer = new byte[size + 64];
        var writer = new ZeroAllocProtobufWriter(buffer);
        OtlpJsonIndexedExpander.WriteFromJson(ref writer, name, utf8);

        Assert.Equal(size, writer.BytesWritten); // size pass and write pass agree byte for byte
        return buffer.AsSpan(0, writer.BytesWritten).ToArray();
    }

    private static (string Key, string Value) Expand(string name, string json)
    {
        var reader = new ProtoReader(Encode(name, json));
        Assert.Equal((6u, 2u), reader.ReadTag()); // LogRecord.attributes
        var attribute = new ProtoReader(reader.ReadBytes());
        Assert.True(reader.End);
        return DecodeKeyValue(ref attribute);
    }

    private static (string Key, string Value) DecodeKeyValue(ref ProtoReader kv)
    {
        string key = "";
        string value = "<missing>";
        while (!kv.End)
        {
            var (field, wire) = kv.ReadTag();
            Assert.Equal(2u, wire);
            if (field == 1) key = Encoding.UTF8.GetString(kv.ReadBytes());
            else if (field == 2) value = DecodeAnyValue(kv.ReadBytes());
            else Assert.Fail($"Unexpected KeyValue field {field}");
        }
        return (key, value);
    }

    private static string DecodeAnyValue(ReadOnlySpan<byte> bytes)
    {
        var any = new ProtoReader(bytes);
        if (any.End) return "null";

        var (field, wire) = any.ReadTag();
        string result = (field, wire) switch
        {
            (1, 2) => "\"" + Encoding.UTF8.GetString(any.ReadBytes()) + "\"",
            (2, 0) => any.ReadVarInt() != 0 ? "true" : "false",
            (3, 0) => "i:" + ((long)any.ReadVarInt()).ToString(CultureInfo.InvariantCulture),
            (4, 1) => "d:" + BitConverter.UInt64BitsToDouble(any.ReadFixed64()).ToString("R", CultureInfo.InvariantCulture),
            (5, 2) => DecodeRepeated(any.ReadBytes(), '[', ']', static (ref ProtoReader r) => DecodeAnyValue(r.ReadBytes())),
            (6, 2) => DecodeRepeated(any.ReadBytes(), '{', '}', static (ref ProtoReader r) =>
            {
                var kv = new ProtoReader(r.ReadBytes());
                var (key, value) = DecodeKeyValue(ref kv);
                return key + ":" + value;
            }),
            _ => throw new InvalidOperationException($"Unexpected AnyValue field {field} (wire type {wire})"),
        };
        Assert.True(any.End); // exactly one value field
        return result;
    }

    private delegate string ElementDecoder(ref ProtoReader reader);

    private static string DecodeRepeated(ReadOnlySpan<byte> bytes, char open, char close, ElementDecoder element)
    {
        var reader = new ProtoReader(bytes);
        var parts = new List<string>();
        while (!reader.End)
        {
            Assert.Equal((1u, 2u), reader.ReadTag()); // KeyValueList.values / ArrayValue.values
            parts.Add(element(ref reader));
        }
        return open + string.Join(",", parts) + close;
    }

    private ref struct ProtoReader(ReadOnlySpan<byte> data)
    {
        private readonly ReadOnlySpan<byte> _data = data;
        private int _pos;

        public readonly bool End => _pos >= _data.Length;

        public ulong ReadVarInt()
        {
            ulong value = 0;
            for (int shift = 0; ; shift += 7)
            {
                byte b = _data[_pos++];
                value |= (ulong)(b & 0x7F) << shift;
                if (b < 0x80) return value;
            }
        }

        public (uint Field, uint Wire) ReadTag()
        {
            ulong tag = ReadVarInt();
            return ((uint)(tag >> 3), (uint)(tag & 7));
        }

        public ReadOnlySpan<byte> ReadBytes()
        {
            int length = (int)ReadVarInt();
            var slice = _data.Slice(_pos, length);
            _pos += length;
            return slice;
        }

        public ulong ReadFixed64()
        {
            ulong value = System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian(_data[_pos..]);
            _pos += 8;
            return value;
        }
    }

    // ------------------------------------------------------------------
    // Arrays
    // ------------------------------------------------------------------

    [Fact]
    public void ArraysOfScalars_BecomeArrayValues()
    {
        var (key, value) = Expand("payload", """{"tags":["a","b"],"ids":[1,2,3],"ratios":[1.5,2],"flags":[true,false]}""");

        Assert.Equal("payload", key);
        Assert.Equal("""{tags:["a","b"],ids:[i:1,i:2,i:3],ratios:[d:1.5,i:2],flags:[true,false]}""", value);
    }

    [Fact]
    public void ArraysOfObjects_BecomeArraysOfKvLists()
    {
        var (_, value) = Expand("body", """{"routes":[{"id":"r1","port":80},{"id":"r2","tls":true,"hosts":["a.com"]}]}""");

        Assert.Equal("""{routes:[{id:"r1",port:i:80},{id:"r2",tls:true,hosts:["a.com"]}]}""", value);
    }

    [Fact]
    public void NestedArrays_BecomeNestedArrayValues()
    {
        var (_, value) = Expand("m", """{"matrix":[[1,2],[],[["x"]]]}""");

        Assert.Equal("""{matrix:[[i:1,i:2],[],[["x"]]]}""", value);
    }

    [Fact]
    public void EmptyArraysAndObjects_AreKeptEmpty()
    {
        var (_, value) = Expand("e", """{"a":[],"o":{}}""");

        Assert.Equal("{a:[],o:{}}", value);
    }

    [Fact]
    public void NullProperties_AreSkipped_NullArrayElements_KeepTheirPosition()
    {
        var (_, value) = Expand("n", """{"skip":null,"arr":[1,null,2],"kept":"v"}""");

        Assert.Equal("""{arr:[i:1,null,i:2],kept:"v"}""", value);
    }

    [Fact]
    public void RootArray_BecomesArrayValue()
    {
        var (key, value) = Expand("items", """[{"a":1},2,"three"]""");

        Assert.Equal("items", key);
        Assert.Equal("""[{a:i:1},i:2,"three"]""", value);
    }

    // ------------------------------------------------------------------
    // Unchanged behavior
    // ------------------------------------------------------------------

    [Fact]
    public void Objects_StillBecomeNestedKvLists()
    {
        var (_, value) = Expand("user", """{"Aud":"api","TenantId":1242,"Address":{"City":"Tehran","Zip":null}}""");

        Assert.Equal("""{Aud:"api",TenantId:i:1242,Address:{City:"Tehran"}}""", value);
    }

    [Theory]
    [InlineData("\"plain\"")]
    [InlineData("42")]
    [InlineData("true")]
    public void ScalarRoot_IsWrittenAsRawJsonString(string json)
    {
        var (key, value) = Expand("s", json);

        Assert.Equal("s", key);
        Assert.Equal("\"" + json + "\"", value);
    }

    [Fact]
    public void Numbers_MapToIntOrDouble()
    {
        var (_, value) = Expand("n", """{"neg":-5,"big":1e300,"overflow":18446744073709551615,"frac":0.25}""");

        Assert.Equal("{neg:i:-5,big:d:1E+300,overflow:d:1.8446744073709552E+19,frac:d:0.25}", value);
    }

    [Fact]
    public void EscapedKeysAndStrings_AreUnescaped()
    {
        string longEscaped = string.Concat(System.Linq.Enumerable.Repeat("\\u0041\\n", 300)); // grows the scratch buffer
        string longExpected = string.Concat(System.Linq.Enumerable.Repeat("A\n", 300));

        var (_, value) = Expand("x", "{\"k\\u00e9y\":[\"line\\nbreak \\u0041\"],\"long\":\"" + longEscaped + "\",\"plain\":\"p\"}");

        Assert.Equal("{kéy:[\"line\nbreak A\"],long:\"" + longExpected + "\",plain:\"p\"}", value);
    }

    // ------------------------------------------------------------------
    // End to end through the logger (size pass, encode pass and batch stitching)
    // ------------------------------------------------------------------

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public readonly List<byte[]> Bodies = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            byte[] body = await request.Content!.ReadAsByteArrayAsync(cancellationToken);
            lock (Bodies) Bodies.Add(body);
            return new HttpResponseMessage(HttpStatusCode.OK);
        }
    }

    [Fact]
    public async Task JsonIndexed_JsonNodeWithArrays_IsExportedAsArrayValues()
    {
        var handler = new CapturingHandler();
        var provider = new ZeroAllocOtlpLoggerProvider(
            new HttpClient(handler) { BaseAddress = new Uri("http://localhost/v1/logs") }, 16, [], includeFormattedMessage: true);
        var logger = provider.CreateLogger("Gateway");

        var responsePayload = JsonNode.Parse("""{"status":200,"body":{"routes":[{"id":"r1"},{"id":"r2"}],"clusters":["c1","c2"]}}""")!;
        logger.LogInformation($"response {responsePayload:@http.response:json:indexed}");
        await provider.DisposeAsync();
        byte[] request = Assert.Single(handler.Bodies);

        byte[] expected = Encode("http.response", responsePayload.ToJsonString());
        Assert.True(request.AsSpan().IndexOf(expected) >= 0);

        var reader = new ProtoReader(expected);
        reader.ReadTag();
        var attribute = new ProtoReader(reader.ReadBytes());
        var (key, value) = DecodeKeyValue(ref attribute);
        Assert.Equal("http.response", key);
        Assert.Equal("""{status:i:200,body:{routes:[{id:"r1"},{id:"r2"}],clusters:["c1","c2"]}}""", value);
    }
}
