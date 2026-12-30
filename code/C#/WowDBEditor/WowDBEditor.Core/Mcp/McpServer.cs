using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace WowDBEditor.Core.Mcp;

/// <summary>
/// MCP（Model Context Protocol）服务端。
///
/// 只实现 tools 能力：initialize / tools.list / tools.call / ping。
/// 传输支持两种：
///   · stdio —— 每行一个 JSON（也兼容 Content-Length 头的老式帧）；
///   · HTTP  —— 监听 127.0.0.1，POST 一条 JSON-RPC 就回一条，无会话状态（Streamable HTTP 的无状态子集）。
/// stdout 只能出现协议消息，日志一律走 stderr，否则客户端会解析失败。
/// </summary>
public sealed class McpDispatcher : IDisposable
{
    public const string ServerName = "wow-dbc-editor";
    public const string ServerVersion = "1.0.0";

    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private static readonly string[] SupportedProtocolVersions =
    {
        "2025-06-18", "2025-03-26", "2024-11-05"
    };

    private readonly McpTools tools;
    private readonly JsonNode[] toolSchemas;

    public McpDispatcher(McpTools tools)
    {
        this.tools = tools;
        toolSchemas = tools.Tools.Select(t => (JsonNode)new JsonObject
        {
            ["name"] = t.Name,
            ["title"] = t.Title,
            ["description"] = t.Description,
            ["inputSchema"] = JsonNode.Parse(t.InputSchema)!
        }).ToArray();
    }

    public IReadOnlyList<string> ToolNames => tools.Tools.Select(t => t.Name).ToList();

    /// <summary>true = 直连正在运行的编辑器窗口（操作的就是窗口里打开的表）。</summary>
    public bool IsLive => tools.IsLive;

    /// <summary>处理一条 JSON-RPC 消息，返回要回写的 JSON（通知类消息返回 null）。</summary>
    public string Handle(string raw)
    {
        JsonNode parsed;
        try
        {
            parsed = JsonNode.Parse(raw);
        }
        catch (Exception ex)
        {
            return Error(null, -32700, "JSON 解析失败：" + ex.Message);
        }

        if (parsed is not JsonObject request)
            return Error(null, -32600, "请求必须是 JSON 对象。");

        // 批量请求：MCP 不用，但按 JSON-RPC 规范回应一下更稳
        if (parsed is JsonArray batch)
        {
            var results = new JsonArray();
            foreach (var item in batch)
            {
                if (item is not JsonObject single)
                    continue;
                var text = HandleObject(single);
                if (text != null)
                    results.Add(JsonNode.Parse(text));
            }
            return results.Count == 0 ? null : results.ToJsonString(JsonOut);
        }

        return HandleObject(request);
    }

    private string HandleObject(JsonObject request)
    {
        var id = request["id"]?.DeepClone();
        var method = request["method"]?.ToString();
        var isNotification = request["id"] == null;

        if (string.IsNullOrEmpty(method))
            return isNotification ? null : Error(id, -32600, "缺少 method。");

        try
        {
            switch (method)
            {
                case "initialize":
                    return Result(id, InitializeResult(request["params"] as JsonObject));
                case "notifications/initialized":
                case "notifications/cancelled":
                case "notifications/roots/list_changed":
                    return null;
                case "ping":
                    return Result(id, new JsonObject());
                case "tools/list":
                    return Result(id, new JsonObject { ["tools"] = new JsonArray(toolSchemas.Select(s => s.DeepClone()).ToArray()) });
                case "tools/call":
                    return Result(id, CallTool(request["params"] as JsonObject));
                case "resources/list":
                    return Result(id, new JsonObject { ["resources"] = new JsonArray() });
                case "resources/templates/list":
                    return Result(id, new JsonObject { ["resourceTemplates"] = new JsonArray() });
                case "prompts/list":
                    return Result(id, new JsonObject { ["prompts"] = new JsonArray() });
                default:
                    return isNotification ? null : Error(id, -32601, $"不支持的方法：{method}");
            }
        }
        catch (McpToolException ex)
        {
            return isNotification ? null : Error(id, -32602, ex.Message);
        }
        catch (Exception ex)
        {
            return isNotification ? null : Error(id, -32603, ex.GetType().Name + ": " + ex.Message);
        }
    }

    private JsonObject InitializeResult(JsonObject parameters)
    {
        var requested = parameters?["protocolVersion"]?.ToString();
        var version = SupportedProtocolVersions.Contains(requested) ? requested : SupportedProtocolVersions[0];

        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject
            {
                ["tools"] = new JsonObject { ["listChanged"] = false }
            },
            ["serverInfo"] = new JsonObject
            {
                ["name"] = ServerName,
                ["version"] = ServerVersion
            },
            ["instructions"] = tools.IsLive ? LiveInstructions : StandaloneInstructions
        };
    }

    private const string LiveInstructions =
        "已直连正在运行的 Wow DBC/DB2 编辑器窗口：当前表就是窗口里打开的那张，你的改动会实时出现在界面网格里，" +
        "用户按 Ctrl+Z 也能撤销；保存走窗口的保存（带 .bak 备份）。\n" +
        "所有工具的 path 都可以省略——省略即操作窗口当前表；也可以只写 table 表名（例如 \"Achievement\" 或 \"Spell.dbc\"）。\n" +
        "换表用 open_table（{\"table\":\"Spell\"} 或 {\"path\":\"D:\\\\...\\\\Spell.dbc\"}）；当前表有未保存改动时 open_table 会拒绝，" +
        "先 save_table 保存或 reload_table 丢弃。\n" +
        "典型流程：describe_table 看字段 → read_rows 定位行 → update_rows 改值（可先 dryRun）→ save_table 落盘。\n" +
        "批量改/删必须有 where 条件（除非显式 allowAll=true），单次命中行数有上限。比较两个表用 compare_tables（A 可省略=当前表）；" +
        "表头字段数写少用 inspect_wdbc_header / fix_wdbc_header。";

    private const string StandaloneInstructions =
        "这是 Wow DBC/DB2 编辑器的 MCP 接口（独立模式：没有连到正在运行的编辑器窗口）。\n" +
        "首次操作某张表传 path（完整路径）或 table（只写表名，如 \"Achievement\"，会自动在已打开/最近打开/上次目录里找）；" +
        "同一张表打开后后续调用可省略 path。\n" +
        "典型流程：describe_table 看字段 → read_rows 定位行 → update_rows 改值（可先 dryRun）→ save_table 落盘（默认自动备份 .bak-时间戳）。\n" +
        "修改只在内存里生效，不调用 save_table 不会写文件；改错了用 reload_table 丢弃。批量改/删必须有 where 条件（除非 allowAll=true）。\n" +
        "比较两个表用 compare_tables；表头字段数写少用 inspect_wdbc_header / fix_wdbc_header。";

    private JsonObject CallTool(JsonObject parameters)
    {
        var name = parameters?["name"]?.ToString();
        if (string.IsNullOrWhiteSpace(name))
            throw new McpToolException("tools/call 缺少 name。");

        var arguments = parameters["arguments"] as JsonObject ?? new JsonObject();

        string text;
        var isError = false;
        try
        {
            text = tools.Invoke(name, arguments);
        }
        catch (McpToolException ex)
        {
            text = "错误：" + ex.Message;
            isError = true;
        }
        catch (Exception ex)
        {
            text = "工具执行失败：" + ex.GetType().Name + "：" + ex.Message;
            isError = true;
        }

        return new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject
            {
                ["type"] = "text",
                ["text"] = text
            }),
            ["isError"] = isError
        };
    }

    private static string Result(JsonNode id, JsonNode result) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        }.ToJsonString(JsonOut);

    private static string Error(JsonNode id, int code, string message) =>
        new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["error"] = new JsonObject
            {
                ["code"] = code,
                ["message"] = message
            }
        }.ToJsonString(JsonOut);

    public void Dispose() => tools.Dispose();
}

public static class McpTransports
{
    /// <summary>
    /// stdio：按行读 JSON-RPC，按行回写，阻塞到输入结束。
    /// 如果发现正在运行的编辑器窗口（%APPDATA%\WowDBEditor\mcp-endpoint.json 且健康检查通过），
    /// 自动转成“直连窗口”——AI 操作的就是窗口里打开的那张表；否则以独立模式在本进程里跑工具。
    /// 设环境变量 WOWDBEDITOR_MCP_NO_LIVE=1 可强制独立模式。
    /// </summary>
    public static void RunStdio(Stream input, Stream output, TextWriter log = null)
    {
        var allowLive = Environment.GetEnvironmentVariable("WOWDBEDITOR_MCP_NO_LIVE") != "1";
        if (allowLive && McpEndpoint.TryConnect(out var liveUrl))
        {
            log?.WriteLine($"[mcp] 发现运行中的编辑器窗口：{liveUrl} → 直连模式（操作窗口当前打开的表）");
            McpStdioProxy.Run(liveUrl, input, output, log);
            return;
        }

        using var tools = McpContext.CreateTools(out var definitionDirectory);
        log?.WriteLine($"[mcp] 独立模式启动（未发现运行中的编辑器窗口），定义目录：{definitionDirectory}");

        using var dispatcher = new McpDispatcher(tools);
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

            log?.WriteLine("[mcp] << " + McpHttpServer.Shorten(message));
            var response = dispatcher.Handle(message);
            if (response == null)
                continue;

            log?.WriteLine("[mcp] >> " + McpHttpServer.Shorten(response));
            writer.Write(response);
            writer.Write('\n');
            writer.Flush();
        }
    }

    /// <summary>独立模式的回环 HTTP：POST /mcp 一条 JSON-RPC 回一条；GET / 返回状态。</summary>
    public static void RunHttp(int port, TextWriter log = null)
    {
        using var tools = McpContext.CreateTools(out var definitionDirectory);
        using var dispatcher = new McpDispatcher(tools);
        log?.WriteLine($"[mcp] HTTP 模式监听 http://127.0.0.1:{port}/mcp（定义目录：{definitionDirectory}）");

        using var server = new McpHttpServer(dispatcher.Handle, () => StatusJson(dispatcher), log);
        server.RunBlocking(port);
    }

    /// <summary>GET / 与 /health 的状态 JSON（ok:true 是自动发现探测的握手标记）。</summary>
    public static string StatusJson(McpDispatcher dispatcher)
    {
        var payload = new JsonObject
        {
            ["ok"] = true,
            ["server"] = McpDispatcher.ServerName,
            ["version"] = McpDispatcher.ServerVersion,
            ["mode"] = dispatcher.IsLive ? "live" : "standalone",
            ["transport"] = "http",
            ["endpoint"] = "/mcp",
            ["pid"] = Environment.ProcessId,
            ["tools"] = new JsonArray(dispatcher.ToolNames.Select(n => (JsonNode)n).ToArray())
        };
        return payload.ToJsonString(new JsonSerializerOptions { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    }
}

/// <summary>按行（或 Content-Length 帧）从流里拆消息的读取器。</summary>
internal sealed class MessageReader
{
    private readonly Stream stream;
    private readonly byte[] buffer = new byte[64 * 1024];
    private int position;
    private int length;

    public MessageReader(Stream stream) => this.stream = stream;

    public string ReadMessage()
    {
        var line = ReadLine();
        if (line == null)
            return null;

        // 兼容 LSP 风格的 Content-Length 头（少数老客户端还在用）
        if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase) ||
            line.StartsWith("content-length:", StringComparison.OrdinalIgnoreCase))
        {
            var size = 0;
            int.TryParse(line[(line.IndexOf(':') + 1)..].Trim(), out size);
            while (true)
            {
                var header = ReadLine();
                if (header == null)
                    return null;
                if (header.Length == 0)
                    break;
            }

            if (size <= 0)
                return "";
            var payload = new byte[size];
            ReadExactly(payload);
            return Encoding.UTF8.GetString(payload).TrimStart('\uFEFF');
        }

        return line.TrimStart('\uFEFF');
    }

    private string ReadLine()
    {
        var builder = new List<byte>(256);
        while (true)
        {
            if (position >= length)
            {
                length = stream.Read(buffer, 0, buffer.Length);
                position = 0;
                if (length <= 0)
                    return builder.Count > 0 ? Encoding.UTF8.GetString(builder.ToArray()) : null;
            }

            var b = buffer[position++];
            if (b == (byte)'\n')
                break;
            if (b != (byte)'\r')
                builder.Add(b);
        }

        return Encoding.UTF8.GetString(builder.ToArray());
    }

    private void ReadExactly(byte[] target)
    {
        var offset = 0;
        while (offset < target.Length)
        {
            if (position >= length)
            {
                length = stream.Read(buffer, 0, buffer.Length);
                position = 0;
                if (length <= 0)
                    return;
            }

            var take = Math.Min(target.Length - offset, length - position);
            Array.Copy(buffer, position, target, offset, take);
            position += take;
            offset += take;
        }
    }
}