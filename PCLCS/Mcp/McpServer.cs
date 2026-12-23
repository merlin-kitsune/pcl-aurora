using System.Security.Cryptography;

namespace PCLCS;

/// <summary>本机 MCP 服务。仅显式启用时创建密钥，按 Windows 用户及启动器目录隔离。</summary>
public sealed class McpServer {
    internal const string ServerName = "pcl-aurora";
    public const string Address = "http://127.0.0.1:26772/mcp/";
    private const int BodyLimit = 64 * 1024;
    private readonly string _keyFile;
    private readonly string _legacyKeyFile;
    private readonly McpProtocol _protocol;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _slots = new(8);
    private HttpListener? _listener;
    private CancellationTokenSource? _stop;
    private string? _key;
    // 同一安装目录的第二个窗口不能删除正在使用的凭据。
    private FileStream? _keyLease;
    private bool _closed;
    public bool Running { get { lock (_gate) return _listener != null; } }
    public bool Enabled { get; private set; }
    public string Status { get; private set; } = "未开启";

    public McpServer(string version, Func<string, JObject, McpInvocation, JObject> call) {
        _protocol = new McpProtocol(version, call);
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string file = InstanceId(AppDomain.CurrentDomain.BaseDirectory) + ".key";
        _keyFile = Path.Combine(local, "PCL Aurora", "MCP", file);
        _legacyKeyFile = Path.Combine(local, "PCL Reborn", "MCP", file);
    }

    public static string InstanceId(string path) {
        using var sha = SHA256.Create();
        var bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar).ToUpperInvariant()));
        return BitConverter.ToString(bytes, 0, 16).Replace("-", "").ToLowerInvariant();
    }

    public void Restore() {
        lock (_gate) {
            if (File.Exists(_keyFile) || File.Exists(_legacyKeyFile)) Enable();
        }
    }

    public void Enable() {
        lock (_gate) {
            if (_closed || _listener != null) return;
            Enabled = File.Exists(_keyFile) || File.Exists(_legacyKeyFile);
            HttpListener? listener = null;
            try {
                var endpoint = new Uri(Address);
                string localhostPrefix = $"http://localhost:{endpoint.Port}{endpoint.AbsolutePath}";
                try {
                    var dual = new HttpListener();
                    try {
                        dual.Prefixes.Add(Address);
                        dual.Prefixes.Add(localhostPrefix);
                        dual.Start();
                        listener = dual;
                    } catch {
                        dual.Close();
                        throw;
                    }
                } catch (HttpListenerException dualEx) {
                    // 部分系统策略不允许非管理员附加 localhost 前缀，回退到仅绑定 127.0.0.1。
                    Logger.Warn($"MCP 附带绑定 localhost 失败（ErrorCode={dualEx.ErrorCode}），回退为仅监听 {Address}", LogBehavior.None);
                    var single = new HttpListener();
                    try {
                        single.Prefixes.Add(Address);
                        single.Start();
                        listener = single;
                    } catch {
                        single.Close();
                        throw;
                    }
                }
                var raw = new byte[32];
                if (Enabled) {
                    // 只迁移当前安装目录的有效 DPAPI 文件，不覆盖已有 Aurora 凭据。
                    string source = File.Exists(_keyFile) ? _keyFile : _legacyKeyFile;
                    if (new FileInfo(source).Length > 4096) throw new CryptographicException();
                    raw = ProtectedData.Unprotect(File.ReadAllBytes(source), null, DataProtectionScope.CurrentUser);
                    if (raw.Length != 32) throw new CryptographicException();
                    if (source == _legacyKeyFile) {
                        Directory.CreateDirectory(Path.GetDirectoryName(_keyFile)!);
                        File.Move(source, _keyFile);
                    }
                } else {
                    using var rng = RandomNumberGenerator.Create();
                    rng.GetBytes(raw);
                    var data = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
                    Directory.CreateDirectory(Path.GetDirectoryName(_keyFile)!);
                    using var file = new FileStream(_keyFile, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                    file.Write(data, 0, data.Length);
                }
                _keyLease = new FileStream(_keyFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                var key = Convert.ToBase64String(raw).TrimEnd('=').Replace('+', '-').Replace('/', '_');
                var stop = new CancellationTokenSource();
                _key = key;
                _listener = listener;
                _stop = stop;
                Enabled = true;
                Status = "运行中";
                Logger.Info($"MCP 服务已启动：{Address}", LogBehavior.None);
                _ = ListenAsync(listener, key, stop.Token);
            } catch (HttpListenerException ex) {
                Status = "无法监听，请检查端口占用和本机权限";
                Logger.Warn($"MCP 服务监听失败：ErrorCode={ex.ErrorCode}，{ex.Message}", LogBehavior.None);
            } catch (CryptographicException ex) {
                Status = "无法读取密钥，请关闭后重新开启";
                Logger.Warn($"MCP 密钥文件读取失败：{ex.GetType().Name} (0x{ex.HResult:X8})", LogBehavior.None);
            } catch (Exception ex) {
                Status = "启动失败，请检查本机密钥文件权限";
                Logger.Warn($"MCP 服务启动失败：{ex.GetType().Name} (0x{ex.HResult:X8})", LogBehavior.None);
            } finally {
                if (listener != null && _listener != listener) listener.Close();
            }
        }
    }

    // 退出保留授权，手动关闭则撤销。即使密钥文件不可写也立即拒绝所有连接。
    public void Disable() {
        lock (_gate) {
            Stop();
            try {
                // 两个版本交替运行可能留下两份凭据。手动关闭时一并撤销，避免重启后旧密钥生效。
                if (File.Exists(_legacyKeyFile)) File.Delete(_legacyKeyFile);
                if (File.Exists(_keyFile)) File.Delete(_keyFile);
                Enabled = false;
                Status = "未开启";
            } catch (Exception ex) {
                Enabled = true;
                Status = "已停止，但密钥删除失败，重启后可能恢复";
                Logger.Warn($"MCP 服务关闭时删除密钥失败：{ex.GetType().Name} (0x{ex.HResult:X8})", LogBehavior.None);
            }
        }
    }

    public void Shutdown() {
        lock (_gate) {
            bool wasRunning = _listener != null;
            _closed = true;
            Stop();
            if (wasRunning) Logger.Info("MCP 服务已随启动器退出而停止", LogBehavior.None);
        }
    }

    private void Stop() {
        _key = null;
        _stop?.Cancel();
        _listener?.Abort();
        _listener = null;
        _stop = null;
        _keyLease?.Dispose();
        _keyLease = null;
    }

    public string Key { get { lock (_gate) return _key ?? throw new InvalidOperationException(); } }
    public string ConfigJson => JsonConvert.SerializeObject(new {
        mcpServers = new Dictionary<string, object> {
            [ServerName] = new { type = "http", url = Address, headers = new { Authorization = "Bearer " + Key } }
        }
    }, Formatting.Indented);

    public static string ConfigPrompt =>
        $"请为当前 MCP 客户端添加本机服务 {ServerName}，使用 Streamable HTTP，地址为 {Address}。"
        + "保留已有配置，优先使用客户端的安全凭据存储或环境变量 PCL_MCP_TOKEN，作为 Authorization 请求头的 Bearer 令牌。"
        + "请让我在本地填写 PCL 的访问密钥，不要在对话、日志或仓库中粘贴密钥。"
        + "配置后仅调用 tools/list 和 pcl_status 验证连接。不得自动授权下载、安装或启动游戏。";

    private async Task ListenAsync(HttpListener listener, string key, CancellationToken token) {
        try {
            while (!token.IsCancellationRequested) {
                var context = await listener.GetContextAsync().ConfigureAwait(false);
                if (!_slots.Wait(0)) {
                    try {
                        context.Response.StatusCode = 503;
                        context.Response.Close();
                    } catch (Exception) { }
                    continue;
                }
                _ = Task.Run(async () => {
                    try { await ServeAsync(context, key, token).ConfigureAwait(false); }
                    catch (Exception ex) {
                        // 客户端断开、超时或服务被关闭。不得记录含请求正文或令牌的异常上下文。
                        if (ex is not OperationCanceledException) {
                            Logger.Warn($"MCP 请求处理异常：{ex.GetType().Name} (0x{ex.HResult:X8})", LogBehavior.None);
                        }
                        try { context.Response.Abort(); } catch (Exception) { }
                    } finally {
                        _slots.Release();
                    }
                });
            }
        } catch (Exception ex) {
            lock (_gate) {
                if (listener != _listener) return;
                Stop();
                Status = "监听已停止，请重新启动服务";
                Logger.Warn($"MCP 监听循环意外停止：{ex.GetType().Name} (0x{ex.HResult:X8})", LogBehavior.None);
            }
        }
    }

    private static bool IsAllowedAuthority(string? value, int port, bool withScheme) {
        if (string.IsNullOrEmpty(value)) return false;
        string prefix = withScheme ? "http://" : "";
        return string.Equals(value, $"{prefix}127.0.0.1:{port}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, $"{prefix}localhost:{port}", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(value, $"{prefix}[::1]:{port}", StringComparison.OrdinalIgnoreCase);
    }

    private static string SanitizeLogField(string? value, int maxLen = 64, bool stripQuery = false) {
        if (string.IsNullOrEmpty(value)) return "";
        string s = value!;
        if (stripQuery) {
            int q = s.IndexOf('?');
            if (q >= 0) s = s.Substring(0, q);
            int h = s.IndexOf('#');
            if (h >= 0) s = s.Substring(0, h);
        }
        var sb = new StringBuilder(Math.Min(s.Length, maxLen));
        foreach (char c in s) {
            if (sb.Length >= maxLen) break;
            if (!char.IsControl(c)) sb.Append(c);
        }
        return sb.ToString();
    }

    private async Task ServeAsync(HttpListenerContext context, string key, CancellationToken token) {
        var request = context.Request;
        using var response = context.Response;
        response.KeepAlive = false;
        response.Headers["Cache-Control"] = "no-store";
        var origin = request.Headers["Origin"];
        var host = request.Headers["Host"];
        var endpoint = new Uri(Address);
        string rawUrl = request.RawUrl ?? "";
        string safeMethod = SanitizeLogField(request.HttpMethod, 16);
        string safePath = SanitizeLogField(rawUrl, 64, stripQuery: true);
        string safeHost = SanitizeLogField(host, 64);
        string pathNoSlash = endpoint.AbsolutePath.TrimEnd('/');
        bool pathAllowed = rawUrl == endpoint.AbsolutePath || (pathNoSlash.Length > 0 && rawUrl == pathNoSlash);
        if (!IPAddress.IsLoopback(request.RemoteEndPoint.Address) || !IPAddress.IsLoopback(request.LocalEndPoint.Address) ||
            !IsAllowedAuthority(host, endpoint.Port, false) || !pathAllowed ||
            (origin != null && !IsAllowedAuthority(origin, endpoint.Port, true))) {
            response.StatusCode = 403;
            Logger.Warn($"MCP 拒绝请求：403 {safeMethod} {safePath} (Host={safeHost})", LogBehavior.None);
            return;
        }
        if (!Authorized(request.Headers["Authorization"], key)) {
            response.StatusCode = 401;
            response.Headers["WWW-Authenticate"] = "Bearer";
            Logger.Warn($"MCP 拒绝请求：401 {safeMethod} {safePath} (认证失败)", LogBehavior.None);
            return;
        }
        if (request.HttpMethod == "DELETE") {
            response.StatusCode = 204;
            response.ContentLength64 = 0;
            return;
        }
        if (request.HttpMethod != "POST") {
            response.StatusCode = 405;
            response.Headers["Allow"] = "POST, DELETE";
            Logger.Warn($"MCP 拒绝请求：405 {safeMethod} {safePath}", LogBehavior.None);
            return;
        }
        if (!string.Equals(request.ContentType?.Split(';')[0].Trim(), "application/json", StringComparison.OrdinalIgnoreCase)) {
            response.StatusCode = 415;
            Logger.Warn($"MCP 拒绝请求：415 {safeMethod} {safePath}", LogBehavior.None);
            return;
        }
        if (request.ContentLength64 > BodyLimit) {
            response.StatusCode = 413;
            Logger.Warn($"MCP 拒绝请求：413 {safeMethod} {safePath}", LogBehavior.None);
            return;
        }
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        using var abort = deadline.Token.Register(() => { try { response.Abort(); } catch (Exception) { } });
        var body = new byte[BodyLimit + 1];
        int length = 0;
        while (length < body.Length) {
            int n = await request.InputStream.ReadAsync(body, length, body.Length - length, deadline.Token).ConfigureAwait(false);
            if (n == 0) break;
            length += n;
        }
        if (length > BodyLimit) {
            response.StatusCode = 413;
            return;
        }
        deadline.CancelAfter(TimeSpan.FromMinutes(2));
        deadline.Token.ThrowIfCancellationRequested();
        using var completed = new CancellationTokenSource();
        // HTTP.sys 对响应流的写入需串行。首次写入、等待探测和提交前复核共用同一个方法。
        var writeLock = new object();
        void Probe() {
            lock (writeLock) {
                deadline.Token.ThrowIfCancellationRequested();
                try {
                    response.OutputStream.WriteByte(32);
                } catch (Exception) {
                    deadline.Cancel();
                    throw new OperationCanceledException();
                }
            }
        }
        Task monitor = Task.CompletedTask;
        var (status, result) = _protocol.Handle(body, length, request.Headers, deadline.Token, () => {
            response.SendChunked = true;
            response.ContentType = "application/json; charset=utf-8";
            Probe();
            monitor = WatchConnection(Probe, completed.Token);
            return Probe;
        });
        completed.Cancel();
        await monitor.ConfigureAwait(false);
        deadline.Token.ThrowIfCancellationRequested();
        if (!response.SendChunked) response.StatusCode = status;
        if (result == null) {
            response.ContentLength64 = 0;
            return;
        }
        var output = Encoding.UTF8.GetBytes(result.ToString(Formatting.None));
        if (!response.SendChunked) {
            if (result["result"]?["protocolVersion"] != null)
                response.Headers["Mcp-Session-Id"] = Guid.NewGuid().ToString("N");
            response.ContentType = "application/json; charset=utf-8";
            response.ContentLength64 = output.Length;
        }
        await response.OutputStream.WriteAsync(output, 0, output.Length, deadline.Token).ConfigureAwait(false);
    }

    // .NET Framework 的 HttpListener 不提供断线令牌。长请求以合法 JSON 前导空白探测连接，
    // 让客户端断开能取消仍在等待确认的操作。先结束探测，再由唯一写入者发送结果。
    private static async Task WatchConnection(Action probe, CancellationToken done) {
        try {
            while (true) {
                await Task.Delay(350, done).ConfigureAwait(false);
                probe();
            }
        } catch (OperationCanceledException) { }
    }

    private static bool Authorized(string? header, string key) {
        const string prefix = "Bearer ";
        if (header == null || header.Length != prefix.Length + key.Length ||
            !header.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        int mismatch = 0;
        for (int i = 0; i < key.Length; i++) mismatch |= header[i + prefix.Length] ^ key[i];
        return mismatch == 0;
    }
}

/// <summary>把连接及取消检查带到实际提交点，避免耗时的路径核对和确认框使先前检查失效。</summary>
public sealed class McpInvocation {
    private readonly Action _probe;
    public CancellationToken Token { get; }
    internal McpInvocation(CancellationToken token, Action probe) {
        Token = token;
        _probe = probe;
    }
    public void CheckConnection() {
        Token.ThrowIfCancellationRequested();
        _probe();
        Token.ThrowIfCancellationRequested();
    }
}
