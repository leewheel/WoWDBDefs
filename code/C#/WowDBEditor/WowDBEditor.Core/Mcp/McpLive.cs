using System.Data;

namespace WowDBEditor.Core.Mcp;

/// <summary>
/// 编辑器窗口（GUI）向 MCP 暴露的“实时文档”接口——这就是“Agent 直接和 APP 对话”的桥：
/// MCP 工具不自己开文件，而是操作窗口里当前打开的那张表（同一个 DbTable / DataTable 实例），
/// 所以 AI 改一个字段，界面网格上立刻能看到；用户按 Ctrl+Z 也能撤销 AI 的改动；保存走窗口的保存逻辑。
///
/// 约定：所有成员都只在 UI 线程上调用（宿主负责把 HTTP 线程的请求切到 UI 线程）。
/// </summary>
public interface IEditorBridge
{
    string DefinitionsDirectory { get; }

    /// <summary>省略目录/路径参数时的默认浏览目录：当前文件所在目录，没开文件时是上次打开目录。</summary>
    string DefaultDirectory { get; }

    IReadOnlyList<string> RecentFiles { get; }

    bool HasDocument { get; }
    string CurrentPath { get; }
    string CurrentBuild { get; }
    DbTable Table { get; }
    DataTable Data { get; }
    bool IsDirty { get; }

    /// <summary>让窗口切换到另一个文件。当前表有未保存修改时必须抛 <see cref="McpToolException"/>（不弹对话框）。</summary>
    void OpenDocument(string path, string build);

    /// <summary>像按了 Ctrl+S：把窗口当前表写到 <paramref name="saveAs"/>（为空则写回原文件），返回结果。</summary>
    SaveResult SaveDocument(string saveAs, bool backup);

    /// <summary>丢弃内存里的修改，从磁盘重新读取窗口当前文件。</summary>
    void ReloadDocument();

    /// <summary>数据被程序改完后让界面刷新（网格、行数、右侧字段面板、标题）。</summary>
    void NotifyEdited();
}

public sealed class SaveResult
{
    public string Path { get; init; }
    public string Backup { get; init; }
    public long Bytes { get; init; }
    public int Rows { get; init; }
}

public static class FileBackup
{
    /// <summary>把文件复制成 &lt;原名&gt;.bak-yyyyMMddHHmmss（同秒重复时加序号），返回备份路径。</summary>
    public static string Create(string path)
    {
        var candidate = path + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
        var n = 2;
        while (File.Exists(candidate))
            candidate = path + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + n++;
        File.Copy(path, candidate);
        return candidate;
    }
}