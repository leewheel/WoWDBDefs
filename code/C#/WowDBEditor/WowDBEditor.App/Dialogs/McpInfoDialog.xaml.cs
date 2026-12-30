using System.IO;
using System.Text.Json;
using System.Windows;
using WowDBEditor.Core;
using WowDBEditor.Core.Mcp;

namespace WowDBEditor.App.Dialogs;

public partial class McpInfoDialog : Window
{
    private readonly string exePath = Environment.ProcessPath ??
                                      Path.Combine(AppContext.BaseDirectory, "WowDBEditor.exe");

    private readonly string liveUrl;

    public McpInfoDialog(string definitionsDirectory, string liveUrl, string statusText, DbTable currentTable)
    {
        InitializeComponent();
        this.liveUrl = liveUrl;

        StatusText.Text = string.IsNullOrEmpty(statusText) ? "MCP 状态未知" : statusText;
        CurrentText.Text = currentTable == null
            ? "当前窗口还没打开文件：AI 可以用 open_table {\"table\":\"表名\"} 让窗口打开，或等你手动打开后再操作。"
            : $"当前窗口打开的表：{Path.GetFileName(currentTable.FilePath)}（{currentTable.RowCount:N0} 行）——AI 省略 path 时操作的就是它。";

        DefinitionHint.Text = string.IsNullOrEmpty(definitionsDirectory)
            ? "⚠ 还没找到 definitions 目录：窗口里的 MCP 服务因此没能启动。请在「工具 → 设置」里指定一次。"
            : "使用的 definitions：" + definitionsDirectory;

        ConfigBox.Text = BuildConfig();
    }

    private string BuildConfig()
    {
        var url = string.IsNullOrEmpty(liveUrl) ? "http://127.0.0.1:8765/mcp" : liveUrl;

        var http = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["wow-dbc-editor"] = new
                {
                    type = "http",
                    url
                }
            }
        };
        var stdio = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["wow-dbc-editor"] = new
                {
                    command = exePath,
                    args = new[] { "--mcp" }
                }
            }
        };

        var options = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        return "// 方式一（推荐）：支持 HTTP 的客户端 —— 只填 URL，不需要 exe 路径" + Environment.NewLine +
               JsonSerializer.Serialize(http, options) + Environment.NewLine + Environment.NewLine +
               "// 方式二：只支持 stdio 的客户端（Claude Desktop 等）—— 窗口开着时自动直连本窗口" + Environment.NewLine +
               JsonSerializer.Serialize(stdio, options) + Environment.NewLine + Environment.NewLine +
               "// 说明：" + Environment.NewLine +
               "//   · 窗口开着时，两种方式都直连本窗口，AI 操作的就是窗口里打开的表，path 可以省略。" + Environment.NewLine +
               "//   · 用 stdio 且想强制独立模式（不连窗口）：给 exe 加环境变量 WOWDBEDITOR_MCP_NO_LIVE=1。" + Environment.NewLine +
               "//   · 窗口没开时，命令行也可以单独当独立 MCP 服务：WowDBEditor.exe --mcp 或 --mcp-http 8765。" + Environment.NewLine +
               "//   · 端点地址同时写在 %APPDATA%\\WowDBEditor\\mcp-endpoint.json，其它工具可据此自动发现。" + Environment.NewLine +
               Environment.NewLine +
               "// 可用工具（除 open_table 外 path 都可以省略）：" + Environment.NewLine +
               "//   open_table             打开/切换窗口里的表（table 表名或 path）" + Environment.NewLine +
               "//   describe_table         看当前表的字段名/类型/注释" + Environment.NewLine +
               "//   read_rows              按条件查询行" + Environment.NewLine +
               "//   get_row                按 ID 取一行" + Environment.NewLine +
               "//   update_rows            按条件改字段（可 dryRun）" + Environment.NewLine +
               "//   insert_row             新增行" + Environment.NewLine +
               "//   delete_rows            按条件删行" + Environment.NewLine +
               "//   save_table             保存（窗口保存逻辑，自动备份）" + Environment.NewLine +
               "//   reload_table           丢弃未保存改动，重新读盘" + Environment.NewLine +
               "//   list_open_tables       看当前打开的表 / 未保存状态" + Environment.NewLine +
               "//   export_csv             导出 CSV" + Environment.NewLine +
               "//   compare_tables         比较两份表（A 侧可省略 = 当前表）" + Environment.NewLine +
               "//   inspect_wdbc_header    检查表头字段数" + Environment.NewLine +
               "//   fix_wdbc_header        修复表头（只改 4 字节）" + Environment.NewLine +
               "//   scan_wdbc_headers      批量检查/修复表头" + Environment.NewLine +
               "//   list_tables            列出目录里的 dbc/db2";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(ConfigBox.Text);
            MessageBox.Show(this, "配置已复制到剪贴板。", "MCP 接口",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "复制失败：" + ex.Message, "MCP 接口",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}