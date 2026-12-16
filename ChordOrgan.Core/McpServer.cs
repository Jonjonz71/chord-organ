using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ChordOrgan.Core;

/// <summary>
/// Minimal MCP server (Streamable HTTP transport, JSON responses, no SSE) bound to 127.0.0.1 only.
/// POST /mcp with JSON-RPC 2.0: initialize, ping, tools/list, tools/call.
/// </summary>
public sealed class McpServer : IDisposable
{
    readonly OrganTools tools;
    readonly CancellationTokenSource cts = new();
    TcpListener? listener;
    public int Port { get; private set; }
    public bool Running { get; private set; }
    public string? Error { get; private set; }
    static readonly string[] Versions = { "2024-11-05", "2025-03-26", "2025-06-18" };
    static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = false, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public McpServer(OrganTools tools) { this.tools = tools; }

    public bool Start(int port)
    {
        try
        {
            listener = new TcpListener(IPAddress.Loopback, port) { ExclusiveAddressUse = true };
            listener.Start();
            Port = port; Running = true;
            _ = Task.Run(AcceptLoop);
            return true;
        }
        catch (Exception ex)
        {
            Error = ex.Message;
            try { listener?.Stop(); } catch { }
            listener = null;
            return false;
        }
    }

    async Task AcceptLoop()
    {
        while (!cts.IsCancellationRequested && listener != null)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(cts.Token); }
            catch { break; }
            _ = Task.Run(() => Handle(c));
        }
    }

    static int IndexOf(byte[] buf, int len, byte[] pat)
    {
        for (int i = 0; i + pat.Length <= len; i++)
        {
            int j = 0;
            while (j < pat.Length && buf[i + j] == pat[j]) j++;
            if (j == pat.Length) return i;
        }
        return -1;
    }

    async Task Handle(TcpClient client)
    {
        using var _c = client;
        try
        {
            client.NoDelay = true;
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            var s = client.GetStream();
            var ms = new MemoryStream();
            var tmp = new byte[8192];
            var sep = Encoding.ASCII.GetBytes("\r\n\r\n");
            int headerEnd = -1;
            while (headerEnd < 0)
            {
                int n = await s.ReadAsync(tmp, timeout.Token);
                if (n == 0) return;
                ms.Write(tmp, 0, n);
                headerEnd = IndexOf(ms.GetBuffer(), (int)ms.Length, sep);
                if (ms.Length > 65536 && headerEnd < 0) return;
            }
            var head = Encoding.ASCII.GetString(ms.GetBuffer(), 0, headerEnd).Split("\r\n");
            var first = head[0].Split(' ');
            if (first.Length < 2) return;
            string method = first[0].ToUpperInvariant();
            string path = first[1].Split('?')[0];
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in head.Skip(1))
            {
                int k = line.IndexOf(':');
                if (k > 0) headers[line[..k].Trim()] = line[(k + 1)..].Trim();
            }
            int contentLength = headers.TryGetValue("Content-Length", out var cl) && int.TryParse(cl, out var cli) ? cli : 0;
            if (contentLength > 4 * 1024 * 1024) { await Respond(s, 413, "Payload Too Large", "", null); return; }
            var body = new byte[contentLength];
            int have = Math.Min(contentLength, (int)ms.Length - (headerEnd + 4));
            Array.Copy(ms.GetBuffer(), headerEnd + 4, body, 0, have);
            while (have < contentLength)
            {
                int n = await s.ReadAsync(body.AsMemory(have, contentLength - have), timeout.Token);
                if (n == 0) return;
                have += n;
            }

            // Local-only safety: refuse browser pages from other sites (DNS rebinding).
            if (headers.TryGetValue("Origin", out var origin) && origin != "null" && !IsLocal(origin)) { await Respond(s, 403, "Forbidden", "{\"error\":\"origin not allowed\"}", null); return; }
            if (headers.TryGetValue("Host", out var host) && !IsLocalHost(host)) { await Respond(s, 403, "Forbidden", "{\"error\":\"host not allowed\"}", null); return; }

            if (path != "/mcp" && path != "/mcp/")
            {
                if (path == "/" && method == "GET") { await Respond(s, 200, "OK", "{\"name\":\"Chord Organ\",\"mcp\":\"/mcp\"}", null); return; }
                await Respond(s, 404, "Not Found", "{\"error\":\"use /mcp\"}", null); return;
            }
            if (method == "DELETE") { await Respond(s, 200, "OK", "", null); return; }
            if (method == "OPTIONS") { await Respond(s, 204, "No Content", "", null); return; }
            if (method != "POST") { await Respond(s, 405, "Method Not Allowed", "", "Allow: POST, DELETE\r\n"); return; }

            JsonNode? req;
            try { req = JsonNode.Parse(Encoding.UTF8.GetString(body)); }
            catch { await Respond(s, 400, "Bad Request", Err(null, -32700, "Parse error").ToJsonString(JsonOpts), null); return; }

            string? session = null;
            JsonNode? resp;
            if (req is JsonArray batch)
            {
                var outArr = new JsonArray();
                foreach (var m in batch) if (m is JsonObject o && HandleMsg(o, ref session) is JsonNode r) outArr.Add(r);
                resp = outArr.Count > 0 ? outArr : null;
            }
            else if (req is JsonObject o) resp = HandleMsg(o, ref session);
            else resp = Err(null, -32600, "Invalid Request");

            string extra = session != null ? $"Mcp-Session-Id: {session}\r\n" : "";
            if (resp == null) await Respond(s, 202, "Accepted", "", extra);
            else await Respond(s, 200, "OK", resp.ToJsonString(JsonOpts), extra);
        }
        catch (Exception ex) { Settings.Log("MCP: " + ex.Message); }
    }

    static bool IsLocal(string origin)
        => Uri.TryCreate(origin, UriKind.Absolute, out var u) && (u.Host == "127.0.0.1" || u.Host == "localhost" || u.Host == "[::1]" || u.Host == "::1");
    static bool IsLocalHost(string host)
    {
        var h = host.StartsWith("[") ? host[..(host.IndexOf(']') + 1)] : host.Split(':')[0];
        return h is "127.0.0.1" or "localhost" or "[::1]";
    }

    static async Task Respond(NetworkStream s, int code, string reason, string body, string? extraHeaders)
    {
        var b = Encoding.UTF8.GetBytes(body);
        var h = $"HTTP/1.1 {code} {reason}\r\nContent-Type: application/json; charset=utf-8\r\nContent-Length: {b.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extraHeaders}\r\n";
        var hb = Encoding.ASCII.GetBytes(h);
        await s.WriteAsync(hb);
        if (b.Length > 0) await s.WriteAsync(b);
        await s.FlushAsync();
    }

    static JsonObject Err(JsonNode? id, int code, string msg)
        => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = msg } };
    static JsonObject Ok(JsonNode? id, JsonNode result)
        => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

    JsonNode? HandleMsg(JsonObject m, ref string? session)
    {
        var id = m["id"];
        string method = m["method"]?.GetValue<string>() ?? "";
        bool isNotification = !m.ContainsKey("id");
        if (isNotification || method.StartsWith("notifications/")) return null;
        var p = m["params"] as JsonObject;
        try
        {
            switch (method)
            {
                case "initialize":
                {
                    string want = p?["protocolVersion"]?.GetValue<string>() ?? "2025-03-26";
                    session = Guid.NewGuid().ToString("N");
                    return Ok(id, new JsonObject
                    {
                        ["protocolVersion"] = Versions.Contains(want) ? want : "2025-03-26",
                        ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                        ["serverInfo"] = new JsonObject { ["name"] = "chord-organ", ["title"] = "Chord Organ", ["version"] = "0.1.0" },
                        ["instructions"] = "Controls the Chord Organ app: press chord buttons (play_chord), pick a groove style, set levels, and play melodies (play_notes).",
                    });
                }
                case "ping": return Ok(id, new JsonObject());
                case "tools/list": return Ok(id, new JsonObject { ["tools"] = tools.ToolList() });
                case "tools/call":
                {
                    string name = p?["name"]?.GetValue<string>() ?? "";
                    var args = p?["arguments"] as JsonObject;
                    try
                    {
                        var res = tools.Call(name, args);
                        var text = JsonSerializer.Serialize(res, JsonOpts);
                        return Ok(id, new JsonObject
                        {
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                            ["isError"] = false,
                        });
                    }
                    catch (Exception ex)
                    {
                        return Ok(id, new JsonObject
                        {
                            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = "Error: " + ex.Message }),
                            ["isError"] = true,
                        });
                    }
                }
                default: return Err(id, -32601, "Method not found: " + method);
            }
        }
        catch (Exception ex) { return Err(id, -32603, ex.Message); }
    }

    public void Dispose()
    {
        cts.Cancel();
        try { listener?.Stop(); } catch { }
        Running = false;
    }
}
