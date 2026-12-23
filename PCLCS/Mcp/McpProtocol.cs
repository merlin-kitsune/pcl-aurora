using System.Collections.Specialized;

namespace PCLCS;

internal sealed class McpProtocol(string version, Func<string, JObject, McpInvocation, JObject> call) {
    private const string Modern = "2026-07-28";
    private const string Legacy = "2025-11-25";
    private const string Meta = "io.modelcontextprotocol/";
    private static readonly string[] Supported = [Modern, Legacy, "2025-06-18", "2025-03-26"];
    private static readonly UTF8Encoding Utf8 = new(false, true);

    // 旧协议使用会话标识隔离不同客户端恰好相同的请求编号。
    private readonly ConcurrentDictionary<(string Session, string Id), CancellationTokenSource> _active = new();

    internal (int, JObject?) Handle(byte[] body, int length, NameValueCollection headers, CancellationToken token, Func<Action> beginCall) {
        JToken? id = null;
        (int, JObject) Error(int code, string message, int status = 400, object? data = null) {
            var error = new JObject { ["code"] = code, ["message"] = message };
            if (data != null) error["data"] = JObject.FromObject(data);
            return (status, new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["error"] = error });
        }

        JToken input;
        try {
            using var reader = new JsonTextReader(new StringReader(Utf8.GetString(body, 0, length))) {
                DateParseHandling = DateParseHandling.None, MaxDepth = 24
            };
            input = JToken.ReadFrom(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
            if (reader.Read()) return Error(-32700, "Parse error");
        } catch (Exception ex) when (ex is JsonException or DecoderFallbackException or OverflowException) {
            return Error(-32700, "Parse error");
        }

        if (input is not JObject request || request["jsonrpc"]?.ToString() != "2.0" ||
            request["method"]?.Type != JTokenType.String || request["id"]?.Type is not (null or JTokenType.Integer or JTokenType.String) ||
            request["params"] is not (null or JObject)) return Error(-32600, "Invalid request");
        id = request["id"];
        string method = request["method"]!.ToString();
        var parameters = request["params"] as JObject ?? new JObject();
        var meta = parameters["_meta"] as JObject;
        var header = headers["MCP-Protocol-Version"];
        string? declared = meta?[Meta + "protocolVersion"]?.ToString();
        string? protocol = header ?? declared;
        bool modern = protocol == Modern;
        bool negotiatingLegacy = method == "initialize" && declared == null && !modern;
        if (protocol != null && !Supported.Contains(protocol) && !negotiatingLegacy)
            return Error(-32022, "Unsupported protocol version", 400, new { supported = Supported, requested = protocol });
        if (modern || declared != null) {
            if (!modern || header != declared || headers["Mcp-Method"] != method ||
                method == "tools/call" && (headers["Mcp-Name"] == null || headers["Mcp-Name"] != parameters["name"]?.ToString()))
                return Error(-32020, "Header mismatch");
            if (meta?[Meta + "clientCapabilities"] is not JObject ||
                meta[Meta + "clientInfo"] is JToken infoField && (infoField is not JObject client ||
                client["name"]?.Type != JTokenType.String || client["version"]?.Type != JTokenType.String))
                return Error(-32602, "Invalid client metadata");
        }
        var session = headers["Mcp-Session-Id"] ?? "";
        if (!modern && id == null && method == "notifications/cancelled" && parameters["requestId"] is JToken target &&
            _active.TryGetValue((session, target.ToString(Formatting.None)), out var pending)) {
            try { pending.Cancel(); } catch (ObjectDisposedException) { }
        }
        if (id == null) return method.StartsWith("notifications/", StringComparison.Ordinal)
            ? (202, null) : Error(-32600, "Invalid request");

        var info = new { name = McpServer.ServerName, version };
        var capabilities = new { tools = new { } };
        var result = new JObject();
        switch (method) {
            case "initialize" when !modern:
                var desired = parameters["protocolVersion"]?.ToString();
                if (desired == null) return Error(-32602, "Missing protocolVersion");
                result = JObject.FromObject(new {
                    protocolVersion = desired != Modern && Supported.Contains(desired) ? desired : Legacy,
                    capabilities, serverInfo = info
                });
                break;
            case "server/discover" when modern:
                result = JObject.FromObject(new { supportedVersions = Supported, capabilities });
                break;
            case "ping":
                break;
            case "tools/list":
                result["tools"] = McpTools.List();
                break;
            case "tools/call": {
                string name = parameters["name"]?.ToString() ?? "";
                var args = parameters["arguments"] as JObject ?? new JObject();
                if (parameters["arguments"] is not (null or JObject) || !McpTools.Accepts(name, args))
                    return Error(-32602, "Unknown tool or invalid arguments", modern ? 400 : 200);
                var requestKey = (session, id.ToString(Formatting.None));
                using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(token);
                if (!modern && !_active.TryAdd(requestKey, requestStop)) return Error(-32600, "Request id already in use");
                JObject output;
                bool failed = false;
                try {
                    output = call(name, args, new McpInvocation(requestStop.Token, beginCall()));
                } catch (Exception ex) {
                    failed = true;
                    var message = ex switch {
                        McpToolException => ex.Message,
                        OperationCanceledException => "操作已取消。",
                        _ => "PCL 未能完成操作，请检查实例、资源平台或任务状态。"
                    };
                    string code = ex switch {
                        McpToolException rejected => rejected.Code,
                        OperationCanceledException => "REQUEST_CANCELED",
                        InvalidDataException => "INVALID_CONTENT",
                        IOException => "IO_ERROR",
                        _ => "REQUEST_FAILED"
                    };
                    output = new JObject { ["error"] = message, ["code"] = code };
                } finally {
                    if (!modern) _active.TryRemove(requestKey, out _);
                }
                result = JObject.FromObject(new {
                    content = new[] { new { type = "text", text = output.ToString(Formatting.None) } },
                    structuredContent = output, isError = failed
                });
                break;
            }
            default:
                return Error(-32601, "Method not found", modern ? 404 : 200);
        }
        if (modern) {
            result["resultType"] = "complete";
            result["_meta"] = new JObject { [Meta + "serverInfo"] = JObject.FromObject(info) };
            if (method is "server/discover" or "tools/list") {
                result["ttlMs"] = 0;
                result["cacheScope"] = "private";
            }
        }
        return (200, new JObject { ["jsonrpc"] = "2.0", ["id"] = id, ["result"] = result });
    }
}
