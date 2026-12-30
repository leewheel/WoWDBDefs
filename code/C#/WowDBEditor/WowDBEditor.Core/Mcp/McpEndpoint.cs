using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WowDBEditor.Core.Mcp;

/// <summary>写进端点发现文件的连接信息。</summary>
public sealed class McpEndpointInfo
{
    public string Url { get; set; }
    public int Port { get; set; }
    public int Pid { get; set; }
    public string DefinitionsDirectory { get; set; }
}

/// <summary>
/// 端点发现：编辑器窗口开着时会把自己的 MCP 地址写进
/// %APPDATA%\WowDBEditor\mcp-endpoint.json。
///   · stdio 模式的 WowDBEditor.exe --mcp 启动时先看这里——有活着的窗口就直接把请求转发过去（直连实时文档）；
///   · 其它工具/脚本也可以读这个文件找到当前窗口的 HTTP 端点。
/// </summary>
public static class McpEndpoint
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>测试用：改写端点文件位置（null 表示默认位置）。</summary>
    public static string OverrideFilePath { get; set; }

    public static string FilePath => OverrideFilePath ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "WowDBEditor", "mcp-endpoint.json");

    public static void Write(McpEndpointInfo info)
    {
        try
        {
            var path = FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(info, JsonOpts));
        }
        catch
        {
            // 端点文件只是便利设施，写不进去不影响服务本身
        }
    }

    public static McpEndpointInfo Read()
    {
        try
        {
            var path = FilePath;
            if (!File.Exists(path))
                return null;
            return JsonSerializer.Deserialize<McpEndpointInfo>(File.ReadAllText(path));
        }
        catch
        {
            return null;
        }
    }

    /// <summary>只删自己的（进程号对得上才删），避免误删另一个实例写的端点。</summary>
    public static void DeleteForPid(int pid)
    {
        try
        {
            var current = Read();
            if (current != null && current.Pid == pid)
                File.Delete(FilePath);
        }
        catch
        {
        }
    }

    /// <summary>探测是否有正在运行的编辑器窗口提供直连 MCP；有则返回其 /mcp 地址。</summary>
    public static bool TryConnect(out string url)
    {
        url = null;
        var info = Read();
        if (info == null || string.IsNullOrWhiteSpace(info.Url) || info.Port <= 0)
            return false;

        try
        {
            using var _ = Process.GetProcessById(info.Pid);
        }
        catch
        {
            return false; // 写文件的进程已经不在了（异常退出留下的陈旧文件）
        }

        try
        {
            using var http = CreateClient(TimeSpan.FromSeconds(2));
            var body = http.GetStringAsync(BaseUrl(info.Url) + "/health").GetAwaiter().GetResult();
            if (body != null && body.Contains("\"ok\":true", StringComparison.Ordinal))
            {
                url = info.Url;
                return true;
            }
        }
        catch
        {
        }

        return false;
    }

    public static string BaseUrl(string url)
    {
        url = url.TrimEnd('/');
        return url.EndsWith("/mcp", StringComparison.OrdinalIgnoreCase) ? url[..^4] : url;
    }

    public static HttpClient CreateClient(TimeSpan timeout) => new(new SocketsHttpHandler
    {
        UseProxy = false, // 本机回环，绝不能走系统代理
        ConnectTimeout = TimeSpan.FromMilliseconds(1500)
    })
    {
        Timeout = timeout
    };
}

/// <summary>
/// 本机回环 HTTP 上的 MCP 传输：POST /mcp 收一条 JSON-RPC 回一条；GET / 与 GET /health 返回状态 JSON。
/// 独立模式（--mcp-http）和窗口内嵌模式共用同一份实现，区别只在 handler / status 从哪来。
/// </summary>
public sealed class McpHttpServer : IDisposable
{
    public const int DefaultPort = 8765;

    private readonly Func<string, string> handler;
    private readonly Func<string> status;
    private readonly TextWriter log;
    private TcpListener listener;
    private Thread thread;
    private volatile bool stopping;

    /// <param name="handler">POST /mcp 的请求正文 → 响应正文；返回 null 表示这是通知，回 202 无正文。</param>
    /// <param name="status">GET / 与 GET /health 返回的 JSON（必须包含 "ok":true）。</param>
    public McpHttpServer(Func<string, string> handler, Func<string> status, TextWriter log = null)
    {
        this.handler = handler ?? throw new ArgumentNullException(nameof(handler));
        this.status = status ?? throw new ArgumentNullException(nameof(status));
        this.log = log;
    }

    public int Port { get; private set; }
    public string Url => $"http://127.0.0.1:{Port}/mcp";

    /// <summary>绑定回环端口并在后台线程接受连接；首选端口被占就往后顺延（最多 20 个）。</summary>
    public void Start(int preferredPort = DefaultPort, int attempts = 20)
    {
        for (var i = 0; i < attempts; i++)
        {
            var candidate = preferredPort + i;
            if (candidate > 65535)
                break;
            var probe = new TcpListener(IPAddress.Loopback, candidate);
            try
            {
                probe.Start();
            }
            catch (SocketException)
            {
                try
                {
                    probe.Stop();
                }
                catch
                {
                }
                continue;
            }

            listener = probe;
            Port = candidate;
            stopping = false;
            thread = new Thread(() => AcceptLoop(probe)) { IsBackground = true, Name = "WowDBEditor.McpHttp" };
            thread.Start();
            return;
        }

        throw new IOException($"无法绑定本机端口 {preferredPort}–{preferredPort + attempts - 1}（可能被其它程序占用）。");
    }

    /// <summary>控制台模式：绑定指定端口并阻塞在接收循环里。</summary>
    public void RunBlocking(int port)
    {
        var l = new TcpListener(IPAddress.Loopback, port);
        l.Start();
        listener = l;
        Port = port;
        stopping = false;
        AcceptLoop(l);
    }

    private void AcceptLoop(TcpListener l)
    {
        while (!stopping)
        {
            TcpClient client;
            try
            {
                client = l.AcceptTcpClient();
            }
            catch (Exception ex)
            {
                if (stopping)
                    break;
                log?.WriteLine("[mcp-http] 接受连接失败：" + ex.Message);
                continue;
            }

            Task.Run(() =>
            {
                using (client)
                {
                    try
                    {
                        HandleClient(client);
                    }
                    catch (Exception ex)
                    {
                        log?.WriteLine("[mcp-http] 处理请求出错：" + ex.Message);
                    }
                }
            });
        }
    }

    private void HandleClient(TcpClient client)
    {
        client.ReceiveTimeout = 30_000;
        using var stream = client.GetStream();

        var headerBytes = new List<byte>();
        var buffer = new byte[1];
        // 读到 \r\n\r\n
        while (stream.Read(buffer, 0, 1) == 1)
        {
            headerBytes.Add(buffer[0]);
            var n = headerBytes.Count;
            if (n >= 4 && headerBytes[n - 4] == '\r' && headerBytes[n - 3] == '\n' &&
                headerBytes[n - 2] == '\r' && headerBytes[n - 1] == '\n')
                break;
            if (n > 64 * 1024)
                return;
        }

        if (headerBytes.Count == 0)
            return;

        var headerText = Encoding.ASCII.GetString(headerBytes.ToArray());
        var lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var requestLine = lines[0].Split(' ');
        var method = requestLine.Length > 0 ? requestLine[0].ToUpperInvariant() : "GET";
        var target = requestLine.Length > 1 ? requestLine[1] : "/";

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 1; i < lines.Length; i++)
        {
            var index = lines[i].IndexOf(':');
            if (index > 0)
                headers[lines[i][..index].Trim()] = lines[i][(index + 1)..].Trim();
        }

        if (method == "OPTIONS")
        {
            WriteResponse(stream, 204, "", "text/plain");
            return;
        }

        if (method == "GET")
        {
            // "/" 和 "/health" 都返回状态；其它路径 404
            if (target == "/" || target.Equals("/health", StringComparison.OrdinalIgnoreCase) || target.StartsWith("/?", StringComparison.Ordinal))
                WriteResponse(stream, 200, status(), "application/json");
            else
                WriteResponse(stream, 404, "{\"error\":\"只有 /mcp（POST）和 /（GET）\"}", "application/json");
            return;
        }

        if (method != "POST" || !target.StartsWith("/mcp", StringComparison.OrdinalIgnoreCase))
        {
            WriteResponse(stream, 405, "{\"error\":\"只支持 POST /mcp\"}", "application/json");
            return;
        }

        var length = headers.TryGetValue("Content-Length", out var text) && int.TryParse(text, out var parsed)
            ? parsed
            : 0;
        if (length <= 0 || length > 32 * 1024 * 1024)
        {
            WriteResponse(stream, 400, "{\"error\":\"缺少或过大的 Content-Length\"}", "application/json");
            return;
        }

        var payload = new byte[length];
        var read = 0;
        while (read < length)
        {
            var n = stream.Read(payload, read, length - read);
            if (n <= 0)
                return;
            read += n;
        }

        var request = Encoding.UTF8.GetString(payload);
        log?.WriteLine("[mcp-http] << " + Shorten(request));
        var response = handler(request);
        if (response == null)
        {
            WriteResponse(stream, 202, "", "text/plain");
            return;
        }

        log?.WriteLine("[mcp-http] >> " + Shorten(response));
        WriteResponse(stream, 200, response, "application/json");
    }

    private static void WriteResponse(Stream stream, int status, string body, string contentType)
    {
        var bytes = Encoding.UTF8.GetBytes(body ?? "");
        var reason = status switch
        {
            200 => "OK",
            202 => "Accepted",
            204 => "No Content",
            400 => "Bad Request",
            404 => "Not Found",
            405 => "Method Not Allowed",
            _ => "OK"
        };

        var head = new StringBuilder();
        head.Append($"HTTP/1.1 {status} {reason}\r\n");
        head.Append($"Content-Type: {contentType}; charset=utf-8\r\n");
        head.Append($"Content-Length: {bytes.Length}\r\n");
        head.Append("Access-Control-Allow-Origin: *\r\n");
        head.Append("Access-Control-Allow-Headers: Content-Type, Accept, MCP-Protocol-Version\r\n");
        head.Append("Access-Control-Allow-Methods: POST, GET, OPTIONS\r\n");
        head.Append("Connection: close\r\n\r\n");

        var headBytes = Encoding.ASCII.GetBytes(head.ToString());
        stream.Write(headBytes);
        if (bytes.Length > 0)
            stream.Write(bytes);
        stream.Flush();
    }

    internal static string Shorten(string text) => text.Length <= 400 ? text : text[..400] + "…";

    public void Dispose()
    {
        stopping = true;
        try
        {
            listener?.Stop();
        }
        catch
        {
        }
    }
}

/// <summary>
/// stdio → 窗口端点的转发器：客户端以为在跟一个普通 stdio MCP 服务说话，
/// 实际每条消息都被转给正在运行的编辑器窗口，所以 AI 操作的是窗口里打开的那张表。
/// </summary>
public static class McpStdioProxy
{
    private static readonly JsonSerializerOptions OutOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public static void Run(string url, Stream input, Stream output, TextWriter log = null)
    {
        using var http = McpEndpoint.CreateClient(TimeSpan.FromMinutes(10));
        var reader = new MessageReader(input);
        using var writer = new StreamWriter(output, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };

        while (true)
        {
            string message;
            try
            {
                message = reader.ReadMessage();
            }
            catch (Exception ex)
            {
                log?.WriteLine("[mcp] 读取失败：" + ex.Message);
                break;
            }

            if (message == null)
                break;
            if (string.IsNullOrWhiteSpace(message))
                continue;

            log?.WriteLine("[mcp] 直连窗口 << " + McpHttpServer.Shorten(message));
            string response = null;
            try
            {
                using var content = new StringContent(message, new UTF8Encoding(false), "application/json");
                using var reply = http.PostAsync(url, content).GetAwaiter().GetResult();
                response = reply.Content.ReadAsStringAsync().GetAwaiter().GetResult();
                if (reply.StatusCode == HttpStatusCode.Accepted || string.IsNullOrEmpty(response))
                    response = null; // 通知没有回复
            }
            catch (Exception ex)
            {
                response = TransportError(message, "编辑器窗口无响应（" + ex.Message + "）。请确认 WowDBEditor 窗口还开着；" +
                                                    "窗口关闭后下次启动会自动退回独立模式。");
            }

            if (response == null)
                continue;

            log?.WriteLine("[mcp] 直连窗口 >> " + McpHttpServer.Shorten(response));
            writer.Write(response);
            writer.Write('\n');
            writer.Flush();
        }
    }

    /// <summary>转发失败时按 JSON-RPC 规范回错误（通知类消息没有 id，不回）。</summary>
    private static string TransportError(string request, string message)
    {
        try
        {
            if (JsonNode.Parse(request) is not JsonObject node)
                return null;
            var id = node["id"];
            if (id == null)
                return null;
            return new JsonObject
            {
                ["jsonrpc"] = "2.0",
                ["id"] = id.DeepClone(),
                ["error"] = new JsonObject
                {
                    ["code"] = -32000,
                    ["message"] = message
                }
            }.ToJsonString(OutOpts);
        }
        catch
        {
            return null;
        }
    }
}