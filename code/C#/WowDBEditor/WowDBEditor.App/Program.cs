using System.Windows;
using WowDBEditor.Core.Mcp;

namespace WowDBEditor.App;

/// <summary>
/// 进程入口。带 --mcp / --mcp-http 时完全不启动 WPF，直接在控制台里跑 MCP 服务；
/// 其余情况走正常的窗口模式（和以前双击 exe 一样）。
/// </summary>
public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        if (TryGetHttpPort(args, out var port))
            return RunMcp(args, port, http: true);

        if (HasSwitch(args, "--mcp"))
            return RunMcp(args, 0, http: false);

        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static int RunMcp(string[] args, int port, bool http)
    {
        var definitions = GetOption(args, "--definitions") ?? GetOption(args, "-d");
        if (!string.IsNullOrWhiteSpace(definitions))
            McpContext.DefinitionsOverride = definitions;

        try
        {
            if (http)
                McpTransports.RunHttp(port, Console.Error);
            else
                McpTransports.RunStdio(Console.OpenStandardInput(), Console.OpenStandardOutput(), Console.Error);
            return 0;
        }
        catch (Exception ex)
        {
            // 启动阶段的错误一定要说清楚，否则客户端只能看到“服务端立即退出”
            Console.Error.WriteLine("[mcp] 启动失败：" + ex);
            return 1;
        }
    }

    private static bool HasSwitch(string[] args, string name) =>
        args.Any(a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));

    private static bool TryGetHttpPort(string[] args, out int port)
    {
        port = 0;
        for (var i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (string.Equals(arg, "--mcp-http", StringComparison.OrdinalIgnoreCase))
            {
                port = 8765;
                if (i + 1 < args.Length && int.TryParse(args[i + 1], out var next) && next is > 0 and < 65536)
                    port = next;
                return true;
            }

            if (arg.StartsWith("--mcp-http=", StringComparison.OrdinalIgnoreCase))
            {
                port = int.TryParse(arg["--mcp-http=".Length..], out var value) && value is > 0 and < 65536
                    ? value
                    : 8765;
                return true;
            }
        }

        return false;
    }

    private static string GetOption(string[] args, string name)
    {
        for (var i = 0; i < args.Length; i++)
        {
            if (string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                return args[i + 1];

            if (args[i].StartsWith(name + "=", StringComparison.OrdinalIgnoreCase))
                return args[i][(name.Length + 1)..];
        }

        return null;
    }
}