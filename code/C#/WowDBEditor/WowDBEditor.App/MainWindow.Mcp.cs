using System.Data;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Windows.Controls;
using WowDBEditor.Core;
using WowDBEditor.Core.Mcp;

namespace WowDBEditor.App;

/// <summary>
/// 把编辑器窗口本身变成 MCP 服务端（直连模式）——Agent 直接和这个窗口对话，不用每次传文件路径：
///   · 窗口启动时自动在 127.0.0.1 上开一个 HTTP MCP 端点（默认 8765，被占用就顺延到下一个空闲端口），
///     只监听本机回环；地址写进 %APPDATA%\WowDBEditor\mcp-endpoint.json，stdio 模式的 --mcp 也会自动找到这里。
///   · 工具操作的就是窗口里打开的那张表（同一个 DbTable / DataTable）：AI 改一个字段，网格上立刻能看到；
///     用户按 Ctrl+Z 还能撤销 AI 的改动；save_table 走窗口的保存（带 .bak 备份）。
///   · 所有与界面有关的调用都切到 UI 线程执行；窗口正忙（例如弹着对话框）时最多等 60 秒再报错。
/// </summary>
public partial class MainWindow : IEditorBridge
{
    private static readonly JsonSerializerOptions McpJsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private McpHttpServer mcpServer;
    private McpDispatcher mcpDispatcher;
    private string mcpError;

    /// <summary>当前窗口的 MCP 地址；没启动则为 null。</summary>
    internal string McpUrl => mcpServer?.Url;

    internal string McpStatusText => mcpServer != null
        ? $"● 运行中：{mcpServer.Url}（本窗口直接提供，不用填 exe 路径）"
        : "○ 未启动" + (string.IsNullOrEmpty(mcpError) ? "" : "：" + mcpError);

    private void StartMcpBridge()
    {
        if (definitions == null)
        {
            mcpError = "没找到 definitions 目录";
            return;
        }

        try
        {
            mcpDispatcher = new McpDispatcher(new McpTools(this));
            mcpServer = new McpHttpServer(McpHandleOnUi, McpStatusOnUi);
            mcpServer.Start(McpHttpServer.DefaultPort);
            McpEndpoint.Write(new McpEndpointInfo
            {
                Url = mcpServer.Url,
                Port = mcpServer.Port,
                Pid = Environment.ProcessId,
                DefinitionsDirectory = definitions.DefinitionsDirectory
            });
        }
        catch (Exception ex)
        {
            mcpError = ex.Message;
            try
            {
                mcpServer?.Dispose();
            }
            catch
            {
            }
            mcpServer = null;
            // 直连没起来不影响正常编辑
        }
    }

    private void StopMcpBridge()
    {
        McpEndpoint.DeleteForPid(Environment.ProcessId);
        try
        {
            mcpServer?.Dispose();
        }
        catch
        {
        }
        mcpServer = null;

        try
        {
            mcpDispatcher?.Dispose(); // 只释放 MCP 会话；窗口里的表归窗口自己管
        }
        catch
        {
        }
        mcpDispatcher = null;
    }

    /// <summary>HTTP 后台线程 → UI 线程：执行一条 JSON-RPC。</summary>
    private string McpHandleOnUi(string raw)
    {
        string Run()
        {
            // 先把界面上正在编辑的单元格提交掉，免得 DataGrid 的编辑缓冲和 MCP 的改动打架
            if (currentTable != null)
            {
                Grid.CommitEdit(DataGridEditingUnit.Cell, true);
                Grid.CommitEdit(DataGridEditingUnit.Row, true);
            }

            return mcpDispatcher.Handle(raw);
        }

        if (Dispatcher.CheckAccess())
            return Run();

        var op = Dispatcher.InvokeAsync(Run);
        try
        {
            if (op.Task.Wait(60_000))
                return op.Task.Result;
        }
        catch (AggregateException ex) when (ex.InnerException != null)
        {
            return JsonRpcError(-32603, ex.InnerException.Message);
        }

        return JsonRpcError(-32001, "编辑器窗口忙（可能正弹着对话框），请稍后重试。");
    }

    /// <summary>GET / 与 GET /health：窗口实时状态（ok:true 是自动发现探测的握手标记）。</summary>
    private string McpStatusOnUi()
    {
        string Build() => JsonSerializer.Serialize(new
        {
            ok = true,
            server = McpDispatcher.ServerName,
            version = McpDispatcher.ServerVersion,
            mode = "live",
            transport = "http",
            endpoint = "/mcp",
            pid = Environment.ProcessId,
            currentFile = currentTable?.FilePath,
            table = currentTable?.TableName,
            rows = currentTable?.RowCount,
            dirty = currentTable != null && isDirty,
            tools = mcpDispatcher?.ToolNames
        }, McpJsonOut);

        if (Dispatcher.CheckAccess())
            return Build();

        try
        {
            var op = Dispatcher.InvokeAsync(Build);
            if (op.Task.Wait(3000))
                return op.Task.Result;
        }
        catch
        {
        }

        return "{\"ok\":true,\"mode\":\"live\",\"busy\":true}";
    }

    private static string JsonRpcError(int code, string message) =>
        "{\"jsonrpc\":\"2.0\",\"id\":null,\"error\":{\"code\":" + code + ",\"message\":" +
        JsonSerializer.Serialize(message, McpJsonOut) + "}}";

    // ---------- IEditorBridge：让 McpTools 直接操作窗口里的这张表 ----------

    string IEditorBridge.DefinitionsDirectory => definitions?.DefinitionsDirectory;

    string IEditorBridge.DefaultDirectory => currentTable != null
        ? Path.GetDirectoryName(currentTable.FilePath)
        : settings.LastOpenDirectory;

    IReadOnlyList<string> IEditorBridge.RecentFiles => settings.RecentFiles;

    bool IEditorBridge.HasDocument => currentTable != null;
    string IEditorBridge.CurrentPath => currentTable?.FilePath;
    string IEditorBridge.CurrentBuild => openedBuild;
    DbTable IEditorBridge.Table => currentTable;
    DataTable IEditorBridge.Data => dataTable;
    bool IEditorBridge.IsDirty => isDirty;

    void IEditorBridge.OpenDocument(string path, string build) => McpOpenDocument(path, build);
    SaveResult IEditorBridge.SaveDocument(string saveAs, bool backup) => McpSaveDocument(saveAs, backup);
    void IEditorBridge.ReloadDocument() => McpReloadDocument();
    void IEditorBridge.NotifyEdited() => McpAfterEdit();

    private void McpOpenDocument(string path, string build)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            throw new McpToolException("文件不存在：" + path);

        if (currentTable != null &&
            string.Equals(currentTable.FilePath, path, StringComparison.OrdinalIgnoreCase) &&
            (string.IsNullOrWhiteSpace(build) || string.Equals(build, openedBuild, StringComparison.OrdinalIgnoreCase)))
            return; // 窗口里已经就是这张表

        if (isDirty)
            throw new McpToolException(
                $"{Path.GetFileName(currentTable.FilePath)} 有未保存的修改，不能直接切换。" +
                "请先 save_table 保存，或 reload_table 丢弃改动，再 open_table。");

        DbTable table;
        try
        {
            table = DbTable.Open(path, definitions, string.IsNullOrWhiteSpace(build) ? null : build);
        }
        catch (DefinitionNotFoundException ex) when (ex.DbdExists && string.IsNullOrWhiteSpace(build) &&
                                                             settings.BuildOverrides.TryGetValue(ex.TableName, out _))
        {
            // 之前为这张表手动选过版本，直接沿用（和界面打开时一致）
            var remembered = settings.BuildOverrides[ex.TableName];
            try
            {
                table = DbTable.Open(path, definitions, remembered);
                build = remembered;
            }
            catch (Exception retryError)
            {
                throw new McpToolException($"按之前记住的版本 {remembered} 打开失败：" + retryError.Message);
            }
        }
        catch (DefinitionNotFoundException ex) when (ex.DbdExists)
        {
            throw new McpToolException(
                $"无法判断 {Path.GetFileName(path)} 的版本（老格式没有 LayoutHash）。请传 build 参数，例如 build=\"12340\"。");
        }
        catch (Exception ex)
        {
            throw new McpToolException("打开失败：" + ex.Message);
        }

        LoadTable(table, build);
        settings.LastOpenDirectory = SafeDialog.Normalize(Path.GetDirectoryName(path));
        settings.AddRecentFile(path);
        settings.Save();
        RebuildRecentMenu();
        SetStatus($"MCP 已打开 {Path.GetFileName(path)}（{table.RowCount:N0} 行{(table.IsGeneric ? "，原始数值模式" : "")}）");
    }

    private SaveResult McpSaveDocument(string saveAs, bool backup)
    {
        if (currentTable == null)
            throw new McpToolException("窗口没有打开任何表。");

        Grid.CommitEdit(DataGridEditingUnit.Cell, true);
        if (!Grid.CommitEdit(DataGridEditingUnit.Row, true))
            throw new McpToolException("界面上有一个正在编辑、输入无效的单元格，请先在窗口里修正或按 Esc 取消，再保存。");

        var targetPath = string.IsNullOrWhiteSpace(saveAs) ? currentTable.FilePath : Path.GetFullPath(saveAs);
        string backupPath = null;
        if (backup && File.Exists(targetPath))
            backupPath = FileBackup.Create(targetPath);

        suppressDirty = true;
        try
        {
            currentTable.Save(dataTable, targetPath); // 成功后 currentTable.FilePath 也会指向新路径
            isDirty = false;
            undo?.Clear(); // 保存后 DataTable 的原始值已更新，撤销基准失效
        }
        catch (Exception ex)
        {
            throw new McpToolException("保存失败：" + ex.Message);
        }
        finally
        {
            suppressDirty = false;
        }

        UpdateTitle();
        UpdateInfoBar();
        // 另存/保存后用到的目录记下来：下次省略路径时按表名找文件还找得到
        settings.LastOpenDirectory = SafeDialog.Normalize(Path.GetDirectoryName(targetPath));
        settings.Save();

        SetStatus($"MCP 已保存：{targetPath}" + (backupPath != null ? $"（备份 {Path.GetFileName(backupPath)}）" : ""));

        return new SaveResult
        {
            Path = targetPath,
            Backup = backupPath,
            Bytes = new FileInfo(targetPath).Length,
            Rows = dataTable.Rows.Cast<DataRow>().Count(r => r.RowState != DataRowState.Deleted)
        };
    }

    private void McpReloadDocument()
    {
        if (currentTable == null)
            throw new McpToolException("窗口没有打开任何表。");

        var path = currentTable.FilePath;
        var build = openedBuild;
        DbTable table;
        try
        {
            table = DbTable.Open(path, definitions, build);
        }
        catch (Exception ex)
        {
            throw new McpToolException("重新读取失败：" + ex.Message);
        }

        LoadTable(table, build);
        SetStatus($"MCP 已重新读取 {Path.GetFileName(path)}（未保存的改动已丢弃）");
    }

    private void McpAfterEdit()
    {
        if (currentTable == null)
            return;

        Grid.Items.Refresh();
        UpdateMatchCount();
        RefreshSelectedRow();
        UpdateTitle();
        SetStatus($"MCP 修改了 {Path.GetFileName(currentTable.FilePath)}（未保存，Ctrl+Z 可撤销）");
    }
}