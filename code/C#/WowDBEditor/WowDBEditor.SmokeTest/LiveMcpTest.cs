using System.Data;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using System.Text.Json.Nodes;
using WowDBEditor.Core;
using WowDBEditor.Core.Mcp;

namespace WowDBEditor.SmokeTest;

/// <summary>
/// “直连窗口”模式验证：MCP 工具不再要求填文件路径，而是操作窗口当前打开的那张表；
/// 以及 HTTP 端点、端点文件自动发现、stdio → 窗口转发这一整套链路。
/// 用一个假的 IEditorBridge 代替 WPF 窗口（行为与 MainWindow.Mcp.cs 一致），全部用真实 DBC 数据。
/// </summary>
public static class LiveMcpTest
{
    /// <summary>模拟编辑器窗口：持有当前表和 DataTable，保存/重载/切换的语义与界面一致。</summary>
    private sealed class FakeEditorBridge : IEditorBridge, IDisposable
    {
        private readonly DefinitionService definitions;
        private readonly List<string> recentFiles = new();
        private DbTable table;
        private DataTable data;

        public FakeEditorBridge(string path, DefinitionService definitions)
        {
            this.definitions = definitions;
            table = DbTable.Open(path, definitions);
            data = table.CreateDataTable();
            recentFiles.Add(table.FilePath);
        }

        public string DefinitionsDirectory => definitions.DefinitionsDirectory;
        public string DefaultDirectory => Path.GetDirectoryName(table.FilePath);
        public IReadOnlyList<string> RecentFiles => recentFiles;

        public bool HasDocument => table != null;
        public string CurrentPath => table?.FilePath;
        public string CurrentBuild => null;
        public DbTable Table => table;
        public DataTable Data => data;
        public bool IsDirty { get; private set; }

        public int NotifyCount { get; private set; }
        public int SaveCount { get; private set; }
        public int ReloadCount { get; private set; }
        public int OpenCount { get; private set; }

        public void OpenDocument(string path, string build)
        {
            if (IsDirty)
                throw new McpToolException($"{Path.GetFileName(CurrentPath)} 有未保存的修改，不能直接切换。请先 save_table 保存，或 reload_table 丢弃改动，再 open_table。");

            var next = DbTable.Open(path, definitions, build);
            table?.Dispose();
            table = next;
            data = table.CreateDataTable();
            IsDirty = false;
            OpenCount++;
            recentFiles.RemoveAll(p => string.Equals(p, table.FilePath, StringComparison.OrdinalIgnoreCase));
            recentFiles.Insert(0, table.FilePath);
        }

        public SaveResult SaveDocument(string saveAs, bool backup)
        {
            var target = string.IsNullOrWhiteSpace(saveAs) ? table.FilePath : Path.GetFullPath(saveAs);
            string backupPath = null;
            if (backup && File.Exists(target))
                backupPath = FileBackup.Create(target);

            table.Save(data, target);
            IsDirty = false;
            SaveCount++;
            return new SaveResult
            {
                Path = target,
                Backup = backupPath,
                Bytes = new FileInfo(target).Length,
                Rows = data.Rows.Cast<DataRow>().Count(r => r.RowState != DataRowState.Deleted)
            };
        }

        public void ReloadDocument()
        {
            var path = table.FilePath;
            var next = DbTable.Open(path, definitions);
            table?.Dispose();
            table = next;
            data = table.CreateDataTable();
            IsDirty = false;
            ReloadCount++;
        }

        public void NotifyEdited()
        {
            IsDirty = true;
            NotifyCount++;
        }

        public void Dispose()
        {
            table?.Dispose();
            table = null;
            data = null;
        }
    }

    public static void Run(string samplePath, string definitionsDir, string workDir)
    {
        var definitions = new DefinitionService(definitionsDir);
        var suffix = Guid.NewGuid().ToString("N")[..6];

        // 窗口当前打开的表（表名与样本一致 → 有完整定义）
        var liveDir = Path.Combine(workDir, "live_" + suffix);
        Directory.CreateDirectory(liveDir);
        var livePath = Path.Combine(liveDir, Path.GetFileName(samplePath));
        File.Copy(samplePath, livePath, true);

        // 另一张要 open_table 切过去的表（表名不同 → 原始数值模式也能打开）
        var otherDir = Path.Combine(workDir, "liveOther_" + suffix);
        Directory.CreateDirectory(otherDir);
        var otherPath = Path.Combine(otherDir, "LiveOther_" + suffix + Path.GetExtension(samplePath));
        File.Copy(samplePath, otherPath, true);

        using var bridge = new FakeEditorBridge(livePath, definitions);
        using var tools = new McpTools(bridge);
        Require(tools.IsLive, "McpTools(IEditorBridge) 应为直连模式");

        var idKey = bridge.Table.IdColumn?.Key ?? throw new Exception("样本表没有 ID 列");
        var textColumn = bridge.Table.Columns.First(c => !c.IsId && c.FieldType == typeof(string)).Key;
        var firstId = Convert.ToInt64(bridge.Data.Rows[0][idKey], CultureInfo.InvariantCulture);
        var where = new JsonArray(new JsonObject { ["column"] = idKey, ["op"] = "=", ["value"] = firstId });

        // 1) 完全不传 path：describe / read 都操作窗口当前表
        var described = JsonNode.Parse(tools.Invoke("describe_table", new JsonObject()))!;
        Require(described["live"]!.GetValue<bool>(), "describe_table 应标记 live=true");
        Require(described["path"]!.ToString() == livePath, "describe_table 应操作窗口当前表，实际：" + described["path"]);

        var rows = JsonNode.Parse(tools.Invoke("read_rows", new JsonObject { ["limit"] = 2, ["columns"] = new JsonArray(idKey) }))!;
        Require((int)rows["returned"]! == 2, "read_rows 不传 path 应返回 2 行");

        var one = JsonNode.Parse(tools.Invoke("get_row", new JsonObject { ["id"] = firstId }))!;
        Require(one["row"] != null, "get_row 不传 path 失败");

        // 2) update_rows 不传 path：改窗口里的同一张 DataTable，并通知界面刷新
        var newValue = "LIVE_" + suffix;
        var updated = JsonNode.Parse(tools.Invoke("update_rows", new JsonObject
        {
            ["where"] = where.DeepClone(),
            ["set"] = new JsonObject { [textColumn] = newValue }
        }))!;
        Require((int)updated["updated"]! == 1, "update_rows 应改 1 行");
        Require(updated["dirty"]!.GetValue<bool>(), "update_rows 后 dirty 应为 true");
        Require(Convert.ToString(bridge.Data.Rows[0][textColumn], CultureInfo.InvariantCulture) == newValue,
            "改动应直接落在窗口的 DataTable 上（界面立刻可见）");
        Require(bridge.NotifyCount == 1 && bridge.IsDirty, "改动后应通知界面刷新并标记未保存");

        // 3) 指定了别的文件 → 明确报错并提示先 open_table
        var wrongPath = ExpectError(tools, "read_rows", new JsonObject { ["path"] = otherPath });
        Require(wrongPath.Contains("open_table"), "操作非当前表应提示先 open_table：" + wrongPath);

        // 4) 有未保存修改时 open_table 必须拒绝（保护用户没保存的工作）
        var blocked = ExpectError(tools, "open_table", new JsonObject { ["path"] = otherPath });
        Require(blocked.Contains("未保存的修改"), "有未保存修改时切换应被拒绝：" + blocked);
        Require(bridge.CurrentPath == livePath, "被拒绝后窗口当前表不应变化");

        // 5) save_table 走窗口保存：落盘 + 备份 + dirty 清零
        var saved = JsonNode.Parse(tools.Invoke("save_table", new JsonObject()))!;
        Require(saved["saved"]!.GetValue<bool>() && saved["live"]!.GetValue<bool>(), "save_table 未成功");
        Require(saved["backup"] != null && File.Exists(saved["backup"]!.ToString()), "直连保存应生成备份");
        Require(bridge.SaveCount == 1 && !bridge.IsDirty, "save_table 应调用窗口保存并清除脏标记");
        using (var reopened = DbTable.Open(livePath, definitions))
        {
            var check = reopened.CreateDataTable();
            Require(Convert.ToString(check.Rows[0][textColumn], CultureInfo.InvariantCulture) == newValue,
                "保存后磁盘上的值不对");
            Require(reopened.RowCount == bridge.Table.RowCount, "保存后行数不对");
        }

        // 6) 没有未保存修改后 open_table 可以切换（可以只写 path）
        var switched = JsonNode.Parse(tools.Invoke("open_table", new JsonObject { ["path"] = otherPath }))!;
        Require(switched["path"]!.ToString() == otherPath, "open_table 没有切到新文件");
        Require(bridge.OpenCount == 1, "open_table 应调用窗口切换");
        Require(switched["table"]!.ToString() == Path.GetFileNameWithoutExtension(otherPath), "切换后的表名不对");

        // 7) 可省略表名的工具（list_tables）默认用窗口当前目录
        var listed = JsonNode.Parse(tools.Invoke("list_tables", new JsonObject()))!;
        Require(listed["directory"]!.ToString() == otherDir, "list_tables 不传 directory 应使用当前表所在目录");
        Require((int)listed["returned"]! >= 1, "list_tables 没列出当前目录里的表");

        // 8) reload_table 不传 path：重读窗口当前文件
        var reloaded = JsonNode.Parse(tools.Invoke("reload_table", new JsonObject()))!;
        Require(reloaded["reloaded"]!.GetValue<bool>() && bridge.ReloadCount == 1, "reload_table 应调用窗口重载");

        // 9) 切回原表后：compare_tables 的 A 侧可以省略（= 当前表）
        tools.Invoke("open_table", new JsonObject { ["table"] = Path.GetFileNameWithoutExtension(livePath) });
        Require(bridge.CurrentPath == livePath, "按表名 open_table 没切回原表（当前：" + bridge.CurrentPath + "）");
        var compared = JsonNode.Parse(tools.Invoke("compare_tables", new JsonObject { ["pathB"] = otherPath }))!;
        Require(compared["headline"] != null, "compare_tables A 侧省略失败");

        // 10) list_open_tables 报的是窗口状态
        var open = JsonNode.Parse(tools.Invoke("list_open_tables", new JsonObject()))!;
        Require(open["mode"]!.ToString() == "live" && (int)open["count"]! == 1, "list_open_tables 直连模式输出不对");
        Require(open["currentFile"]!.ToString() == livePath, "list_open_tables 当前文件不对");

        // 11) 工具 schema：path 不再必填，且多了 open_table
        using var dispatcher = new McpDispatcher(tools);
        var init = dispatcher.Handle("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""");
        Require(init != null && init.Contains("直连"), "直连模式的 initialize 说明应提到直连");
        var list = dispatcher.Handle("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""")!;
        var listNode = JsonNode.Parse(list)!;
        var toolArray = listNode["result"]!["tools"]!.AsArray();
        Require(toolArray.Any(t => t!["name"]!.ToString() == "open_table"), "工具清单缺少 open_table");
        foreach (var t in toolArray)
        {
            var schema = t!["inputSchema"]!;
            Require(schema["required"] == null, $"工具 {t["name"]} 的 schema 不应再有 required");
            if (t["name"]!.ToString() is "describe_table" or "read_rows" or "update_rows" or "save_table")
            {
                Require(schema["properties"]!["path"] != null && schema["properties"]!["table"] != null,
                    $"工具 {t["name"]} 的 schema 应带 path 和 table");
            }
        }

        Console.WriteLine("  直连窗口 OK（免 path 读/改/存/重载/切换、未保存保护、schema 放宽）");

        RunHttpAndProxy(livePath, otherPath, definitionsDir, workDir, suffix, newValue, textColumn, firstId);
    }

    /// <summary>HTTP 端点 + 端点文件自动发现 + stdio 转发（客户端以为在跟 stdio 服务说话，实际直连窗口）。</summary>
    private static void RunHttpAndProxy(string livePath, string otherPath, string definitionsDir, string workDir,
        string suffix, string expectedValue, string textColumn, long firstId)
    {
        var definitions = new DefinitionService(definitionsDir);
        var endpointFile = Path.Combine(workDir, "mcp-endpoint-" + suffix + ".json");
        var previousOverride = McpEndpoint.OverrideFilePath;
        McpEndpoint.OverrideFilePath = endpointFile;

        using var bridge = new FakeEditorBridge(livePath, definitions);
        using var tools = new McpTools(bridge);
        using var dispatcher = new McpDispatcher(tools);

        var port = GetFreePort();
        using var server = new McpHttpServer(dispatcher.Handle, () => McpTransports.StatusJson(dispatcher));
        server.Start(port);
        Require(server.Port == port, $"端口 {port} 应可用，实际绑到了 {server.Port}");

        try
        {
            McpEndpoint.Write(new McpEndpointInfo
            {
                Url = server.Url,
                Port = server.Port,
                Pid = Environment.ProcessId,
                DefinitionsDirectory = definitionsDir
            });

            // 自动发现：端点文件 + 进程活着 + /health 握手
            Require(McpEndpoint.TryConnect(out var foundUrl) && foundUrl == server.Url, "端点自动发现失败");

            // GET /health 状态
            using (var http = McpEndpoint.CreateClient(TimeSpan.FromSeconds(5)))
            {
                var health = http.GetStringAsync(McpEndpoint.BaseUrl(server.Url) + "/health").GetAwaiter().GetResult();
                Require(health.Contains("\"ok\":true") && health.Contains("\"mode\":\"live\""),
                    "健康检查返回不对：" + health);
            }

            // stdio 转发：一行一条 JSON-RPC；通知不回；免 path 调用应该改到窗口里的表
            var requests = new List<string>
            {
                """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18"}}""",
                """{"jsonrpc":"2.0","method":"notifications/initialized"}""",
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 2,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject
                    {
                        ["name"] = "read_rows",
                        ["arguments"] = new JsonObject
                        {
                            ["where"] = new JsonArray(new JsonObject { ["column"] = "ID", ["op"] = "=", ["value"] = firstId }),
                            ["limit"] = 1
                        }
                    }
                }.ToJsonString(),
                new JsonObject
                {
                    ["jsonrpc"] = "2.0",
                    ["id"] = 3,
                    ["method"] = "tools/call",
                    ["params"] = new JsonObject
                    {
                        ["name"] = "update_rows",
                        ["arguments"] = new JsonObject
                        {
                            ["where"] = new JsonArray(new JsonObject { ["column"] = "ID", ["op"] = "=", ["value"] = firstId }),
                            ["set"] = new JsonObject { [textColumn] = "PROXY_" + suffix }
                        }
                    }
                }.ToJsonString(),
                """{"jsonrpc":"2.0","id":4,"method":"tools/list"}"""
            };

            var inputText = string.Join("\n", requests) + "\n";
            using var input = new MemoryStream(Encoding.UTF8.GetBytes(inputText));
            using var output = new MemoryStream();
            McpStdioProxy.Run(server.Url, input, output);

            var lines = Encoding.UTF8.GetString(output.ToArray())
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            Require(lines.Length == 4, $"转发应产生 4 条响应（通知不回），实际 {lines.Length} 条：{string.Join(" | ", lines.Select(l => l.Length > 120 ? l[..120] : l))}");
            Require(lines[0].Contains("\"id\":1") && lines[0].Contains("直连"), "第 1 条应是 initialize 且说明为直连模式");
            Require(lines[1].Contains("\"id\":2") && lines[1].Contains(expectedValue), "第 2 条应是 read_rows 且读到窗口里的值");
            Require(lines[2].Contains("\"id\":3") && lines[2].Contains("\"isError\":false"), "第 3 条 update_rows 失败：" + lines[2]);
            Require(lines[3].Contains("\"id\":4") && lines[3].Contains("open_table"), "第 4 条应是 tools/list");
            Require(bridge.IsDirty && Convert.ToString(bridge.Data.Rows[0][textColumn], CultureInfo.InvariantCulture) == "PROXY_" + suffix,
                "stdio 转发的 update_rows 应改到窗口里的 DataTable");

            // 端口已释放后，转发要给出可读错误而不是静默卡死
            server.Dispose();
            using var input2 = new MemoryStream(Encoding.UTF8.GetBytes("""{"jsonrpc":"2.0","id":7,"method":"ping"}""" + "\n"));
            using var output2 = new MemoryStream();
            McpStdioProxy.Run(server.Url, input2, output2);
            var text2 = Encoding.UTF8.GetString(output2.ToArray());
            Require(text2.Contains("\"id\":7") && text2.Contains("-32000"), "窗口失联时转发应回 JSON-RPC 错误：" + text2);
        }
        finally
        {
            server.Dispose();
            McpEndpoint.DeleteForPid(Environment.ProcessId);
            McpEndpoint.OverrideFilePath = previousOverride;
            try
            {
                if (File.Exists(endpointFile))
                    File.Delete(endpointFile);
            }
            catch
            {
            }
        }

        Console.WriteLine("  HTTP 端点 + 自动发现 + stdio 转发 OK（无路径调用打到窗口里的表）");
    }

    private static int GetFreePort()
    {
        var probe = new TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        try
        {
            return ((IPEndPoint)probe.LocalEndpoint).Port;
        }
        finally
        {
            probe.Stop();
        }
    }

    private static string ExpectError(McpTools tools, string name, JsonObject args)
    {
        try
        {
            tools.Invoke(name, args);
        }
        catch (McpToolException ex)
        {
            return ex.Message;
        }

        throw new Exception($"{name} 本应报错但成功了");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new Exception(message);
    }
}