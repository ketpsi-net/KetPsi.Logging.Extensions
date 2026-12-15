#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// A local OTLP/HTTP (protobuf) receiver for the fair comparison. It runs in its own process, so its work and
/// allocations never show up in the benchmark process. It decodes every request down to the LogRecord level and
/// counts records per port (one port per exporter), so the benchmark can check that every record was delivered.
/// </summary>
public static class OtlpCountingReceiver
{
    public const int MicrosoftPort = 54318;
    public const int KetPsiPort = 54319;

    private sealed class Arm
    {
        public long Requests, Records, Discarded, Bytes, Malformed;
        public volatile string? Sample;
    }

    private static readonly ConcurrentDictionary<int, Arm> Arms = new();

    public static async Task RunAsync()
    {
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{MicrosoftPort}/");
        listener.Prefixes.Add($"http://localhost:{KetPsiPort}/");
        listener.Start();
        Console.WriteLine($"OTLP receiver listening on {MicrosoftPort} (Microsoft) and {KetPsiPort} (KetPsi).");

        var loops = new Task[Environment.ProcessorCount];
        for (int i = 0; i < loops.Length; i++)
        {
            loops[i] = Task.Run(async () =>
            {
                while (listener.IsListening)
                {
                    HttpListenerContext context;
                    try { context = await listener.GetContextAsync(); }
                    catch { return; }
                    try { Handle(context); }
                    catch (Exception ex) { Console.Error.WriteLine(ex); try { context.Response.Abort(); } catch { } }
                }
            });
        }
        await Task.WhenAll(loops);
    }

    private static void Handle(HttpListenerContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var arm = Arms.GetOrAdd(request.Url!.Port, _ => new Arm());
        string path = request.Url.AbsolutePath;

        if (request.HttpMethod == "POST" && path == "/v1/logs")
        {
            int length = (int)request.ContentLength64;
            byte[] body = ArrayPool<byte>.Shared.Rent(Math.Max(length, 1));
            try
            {
                int read = 0;
                using (var input = request.InputStream)
                {
                    int n;
                    while (read < length && (n = input.Read(body, read, length - read)) > 0) read += n;
                }

                Interlocked.Increment(ref arm.Requests);
                Interlocked.Add(ref arm.Bytes, read);
                if (read != length || !TryCount(body.AsSpan(0, read), arm, out long records, out long discarded))
                {
                    Interlocked.Increment(ref arm.Malformed);
                }
                else
                {
                    Interlocked.Add(ref arm.Records, records);
                    Interlocked.Add(ref arm.Discarded, discarded);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(body);
            }

            response.StatusCode = 200;
            response.ContentType = "application/x-protobuf";
            response.ContentLength64 = 0;
            response.Close();
            return;
        }

        string text;
        if (path == "/reset")
        {
            Arms[request.Url.Port] = new Arm();
            text = "ok";
        }
        else if (path == "/stats")
        {
            text = $"{Interlocked.Read(ref arm.Requests)} {Interlocked.Read(ref arm.Records)} {Interlocked.Read(ref arm.Discarded)} {Interlocked.Read(ref arm.Bytes)} {Interlocked.Read(ref arm.Malformed)}\n{arm.Sample}";
        }
        else
        {
            response.StatusCode = 404;
            response.Close();
            return;
        }

        byte[] bytes = Encoding.UTF8.GetBytes(text);
        response.StatusCode = 200;
        response.ContentType = "text/plain";
        response.ContentLength64 = bytes.Length;
        response.OutputStream.Write(bytes);
        response.Close();
    }

    // ExportLogsServiceRequest{1: ResourceLogs{2: ScopeLogs{2: LogRecord, 15: discarded record (KetPsi)}}}
    private static bool TryCount(ReadOnlySpan<byte> request, Arm arm, out long records, out long discarded)
    {
        records = 0;
        discarded = 0;
        var reader = new Reader(request);
        while (reader.Next(out int field, out int wire, out var resourceLogs))
        {
            if (field != 1 || wire != 2) continue;
            var rl = new Reader(resourceLogs);
            while (rl.Next(out int rlField, out int rlWire, out var scopeLogs))
            {
                if (rlField != 2 || rlWire != 2) continue;
                var sl = new Reader(scopeLogs);
                while (sl.Next(out int slField, out int slWire, out var record))
                {
                    if (slField == 2 && slWire == 2)
                    {
                        records++;
                        if (arm.Sample is null) arm.Sample = DescribeRecord(record);
                    }
                    else if (slField == 15)
                    {
                        discarded++;
                    }
                }
                if (sl.Failed) return false;
            }
            if (rl.Failed) return false;
        }
        return !reader.Failed;
    }

    private static string DescribeRecord(ReadOnlySpan<byte> record)
    {
        var sb = new StringBuilder();
        var r = new Reader(record);
        while (r.Next(out int field, out int wire, out var value))
        {
            if (field == 5 && wire == 2) sb.Append("body=").Append(DescribeAnyValue(value)).Append('\n');
            else if (field == 6 && wire == 2)
            {
                var kv = new Reader(value);
                string key = "";
                string val = "";
                while (kv.Next(out int f, out int w, out var v))
                {
                    if (f == 1 && w == 2) key = Encoding.UTF8.GetString(v);
                    else if (f == 2 && w == 2) val = DescribeAnyValue(v);
                }
                sb.Append("attr ").Append(key).Append('=').Append(val).Append('\n');
            }
            else if (field == 3 && wire == 2) sb.Append("severity_text=").Append(Encoding.UTF8.GetString(value)).Append('\n');
        }
        return sb.ToString();
    }

    private static string DescribeAnyValue(ReadOnlySpan<byte> anyValue)
    {
        var r = new Reader(anyValue);
        if (!r.Next(out int field, out int wire, out var value)) return "(empty)";
        return field switch
        {
            1 when wire == 2 => "string:\"" + Encoding.UTF8.GetString(value) + "\"",
            2 => "bool:" + r.LastVarint,
            3 => "int:" + r.LastVarint,
            4 => "double:" + BitConverter.ToDouble(value),
            _ => $"field{field}",
        };
    }

    private ref struct Reader
    {
        private ReadOnlySpan<byte> _data;
        public bool Failed;
        public ulong LastVarint;

        public Reader(ReadOnlySpan<byte> data) { _data = data; Failed = false; LastVarint = 0; }

        public bool Next(out int field, out int wire, out ReadOnlySpan<byte> value)
        {
            field = 0; wire = 0; value = default;
            if (_data.IsEmpty || Failed) return false;
            if (!ReadVarint(out ulong tag)) return Fail();
            field = (int)(tag >> 3);
            wire = (int)(tag & 7);
            switch (wire)
            {
                case 0:
                    if (!ReadVarint(out LastVarint)) return Fail();
                    return true;
                case 1:
                    if (_data.Length < 8) return Fail();
                    value = _data[..8]; _data = _data[8..];
                    return true;
                case 2:
                    if (!ReadVarint(out ulong len) || (ulong)_data.Length < len) return Fail();
                    value = _data[..(int)len]; _data = _data[(int)len..];
                    return true;
                case 5:
                    if (_data.Length < 4) return Fail();
                    value = _data[..4]; _data = _data[4..];
                    return true;
                default:
                    return Fail();
            }
        }

        private bool Fail() { Failed = true; return false; }

        private bool ReadVarint(out ulong result)
        {
            result = 0;
            for (int shift = 0, i = 0; i < 10 && i < _data.Length; i++, shift += 7)
            {
                byte b = _data[i];
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) { _data = _data[(i + 1)..]; return true; }
            }
            return false;
        }
    }
}
