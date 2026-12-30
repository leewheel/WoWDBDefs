namespace WowDBEditor.Core.Mcp;

/// <summary>
/// MCP 模式下的启动上下文：找到 definitions 目录并建工具集。
/// 命令行传 --definitions 时会写进 <see cref="DefinitionsOverride"/>，优先级最高。
/// </summary>
public static class McpContext
{
    public static string DefinitionsOverride { get; set; }

    public static McpTools CreateTools(out string definitionsDirectory)
    {
        definitionsDirectory = ResolveDefinitionsDirectory();
        if (definitionsDirectory == null)
            throw new InvalidOperationException(
                "找不到 definitions 目录。请把 definitions 放在 exe 同级（或上层目录），" +
                "或用 --definitions <目录> 指定。");
        return new McpTools(definitionsDirectory);
    }

    public static string ResolveDefinitionsDirectory()
    {
        if (!string.IsNullOrWhiteSpace(DefinitionsOverride) && Directory.Exists(DefinitionsOverride))
            return Path.GetFullPath(DefinitionsOverride);

        var fromEnvironment = Environment.GetEnvironmentVariable("WOWDBEDITOR_DEFINITIONS");
        if (!string.IsNullOrWhiteSpace(fromEnvironment) && Directory.Exists(fromEnvironment))
            return Path.GetFullPath(fromEnvironment);

        var fromSettings = AppSettings.Load().DefinitionsDirectory;
        if (!string.IsNullOrWhiteSpace(fromSettings) && Directory.Exists(fromSettings))
            return Path.GetFullPath(fromSettings);

        var fromExe = DefinitionService.FindDefinitionsDirectory(AppContext.BaseDirectory);
        if (fromExe != null)
            return fromExe;

        var fromWorkingDirectory = DefinitionService.FindDefinitionsDirectory(Environment.CurrentDirectory);
        if (fromWorkingDirectory != null)
            return fromWorkingDirectory;

        return null;
    }
}