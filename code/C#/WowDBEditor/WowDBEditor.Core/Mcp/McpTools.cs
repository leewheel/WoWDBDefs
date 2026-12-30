using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using WowDBEditor.Core.Diff;

namespace WowDBEditor.Core.Mcp;

/// <summary>给 AI 看的错误：消息会原样回到模型，所以要说清怎么改。</summary>
public sealed class McpToolException : Exception
{
    public McpToolException(string message) : base(message)
    {
    }
}

public sealed class ToolDescriptor
{
    public string Name { get; init; }
    public string Title { get; init; }
    public string Description { get; init; }
    /// <summary>JSON Schema（字符串形式，tools/list 时原样返回）。</summary>
    public string InputSchema { get; init; }
}

/// <summary>
/// MCP 工具集：把编辑器的读写能力暴露成一组带 JSON Schema 的工具，供 AI 直接调用。
///
/// 设计约定：
///  · 打开的表按文件路径缓存在会话里，改完不马上落盘，必须显式 save_table（和界面里“改了没保存”一致）；
///  · 批量改 / 删默认走条件过滤，且限制最大行数，避免一句 prompt 就把整张表刷掉；
///  · save_table 默认先备份成 .bak-时间戳，出问题能还原。
/// </summary>
public sealed class McpTools : IDisposable
{
    private static readonly JsonSerializerOptions JsonOut = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    private sealed class Session : IDisposable
    {
        public DbTable Table;
        public DataTable Data;
        public string Build;
        public bool Dirty;

        public void Dispose()
        {
            Table?.Dispose();
            Table = null;
            Data = null;
        }
    }

    private readonly DefinitionService definitions;
    private readonly Dictionary<string, Session> sessions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object gate = new();

    // —— 直连窗口模式：操作的是编辑器窗口里当前打开的那张表，不需要传路径 ——
    private readonly IEditorBridge bridge;

    // —— 独立模式：省略 path 时用来按表名找文件的线索 ——
    private readonly string defaultDirectory;
    private readonly IReadOnlyList<string> recentFiles;
    private string activePath; // 最近操作的表：只有一张打开着、或刚打开过它时，后续调用可以省略 path

    public McpTools(string definitionsDirectory, string defaultDirectory = null, IReadOnlyList<string> recentFiles = null)
    {
        if (string.IsNullOrWhiteSpace(definitionsDirectory) || !Directory.Exists(definitionsDirectory))
            throw new ArgumentException("定义目录不存在：" + definitionsDirectory);
        definitions = new DefinitionService(definitionsDirectory);

        if (defaultDirectory == null || recentFiles == null)
        {
            // 沿用界面记下的“上次打开目录 / 最近文件”，这样独立模式下只写表名也能找到文件
            try
            {
                var saved = AppSettings.Load();
                defaultDirectory ??= saved.LastOpenDirectory;
                recentFiles ??= saved.RecentFiles;
            }
            catch
            {
            }
        }

        this.defaultDirectory = defaultDirectory;
        this.recentFiles = recentFiles ?? Array.Empty<string>();
    }

    /// <summary>直连编辑器窗口：所有工具默认操作窗口当前打开的表，不需要传路径。</summary>
    public McpTools(IEditorBridge bridge)
    {
        this.bridge = bridge ?? throw new ArgumentNullException(nameof(bridge));
        if (string.IsNullOrWhiteSpace(bridge.DefinitionsDirectory) || !Directory.Exists(bridge.DefinitionsDirectory))
            throw new ArgumentException("定义目录不存在：" + bridge.DefinitionsDirectory);
        definitions = new DefinitionService(bridge.DefinitionsDirectory);
        recentFiles = bridge.RecentFiles ?? Array.Empty<string>();
    }

    /// <summary>true = 直连正在运行的编辑器窗口。</summary>
    public bool IsLive => bridge != null;

    public IReadOnlyList<ToolDescriptor> Tools { get; } = BuildToolList();

    #region 工具清单

    /// <summary>
    /// 对外的工具清单：在原始定义基础上放宽 schema——path / directory 都可省略（直连窗口时默认就是窗口当前表），
    /// 另加一个 table 参数（只写表名）和一个 open_table 工具。
    /// </summary>
    private static List<ToolDescriptor> BuildToolList()
    {
        var list = new List<ToolDescriptor>
        {
            new()
            {
                Name = "open_table",
                Title = "打开/切换表",
                Description = "直连窗口时让编辑器窗口切换到指定的 DBC/DB2（改完会显示在界面上）；独立模式下把它设为当前表。" +
                              "table 只写表名即可（如 Achievement），或写 path 完整路径。当前表有未保存修改时会拒绝，需要先 save_table 或 reload_table。" +
                              "不带参数调用则返回当前表信息。",
                InputSchema = """
                {
                  "type": "object",
                  "properties": {
                    "path": { "type": "string", "description": "文件完整路径" },
                    "table": { "type": "string", "description": "表名，如 Achievement 或 Spell.dbc（不需要完整路径）" },
                    "build": { "type": "string", "description": "可选，强制指定 BUILD（老格式没有 LayoutHash 时用）" }
                  }
                }
                """
            }
        };

        foreach (var tool in BuildRawToolList())
        {
            list.Add(new ToolDescriptor
            {
                Name = tool.Name,
                Title = tool.Title,
                Description = tool.Description,
                InputSchema = RelaxSchema(tool.InputSchema)
            });
        }

        return list;
    }

    /// <summary>把所有“必须传 path/directory”改成可选，并补上 table 表名参数的说明。</summary>
    private static string RelaxSchema(string schemaJson)
    {
        var node = JsonNode.Parse(schemaJson)!.AsObject();
        var props = node["properties"] as JsonObject ?? new JsonObject();
        node["properties"] = props;

        if (props.ContainsKey("path"))
        {
            props["path"]!["description"] = "文件完整路径。可省略：省略时操作当前打开的表（直连窗口即界面里打开的那张）";
            props["table"] = new JsonObject
            {
                ["type"] = "string",
                ["description"] = "只写表名（如 Achievement 或 Spell.dbc），可替代 path；自动在当前表/已打开/最近打开/上次目录里找"
            };
        }

        if (props.ContainsKey("pathA"))
        {
            props["tableA"] = new JsonObject { ["type"] = "string", ["description"] = "A 侧表名（可替代 pathA）；pathA 省略时默认是当前打开的表" };
            props["tableB"] = new JsonObject { ["type"] = "string", ["description"] = "B 侧表名（可替代 pathB）" };
        }

        if (props.ContainsKey("directory"))
            props["directory"]!["description"] = "要扫描的目录。可省略：默认用当前表所在目录 / 上次打开目录";

        // 必填项在实现里逐项校验并给出明确提示（这里的报错比 schema 校验更可读）
        node.Remove("required");
        return node.ToJsonString(JsonOut);
    }

    private static List<ToolDescriptor> BuildRawToolList() => new()
    {
        new ToolDescriptor
        {
            Name = "list_tables",
            Title = "列出目录里的 DBC/DB2",
            Description = "列出目录下的 .dbc/.db2 文件及基础信息（格式、行数、字段数、记录长度、表头是否需要修复）。用于先摸清一个客户端目录里有哪些表。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "directory": { "type": "string", "description": "要扫描的目录，例如 G:\\WOW-COA\\...\\DBFilesClient" },
                "recursive": { "type": "boolean", "description": "是否包含子目录，默认 false" },
                "nameFilter": { "type": "string", "description": "文件名包含的关键字（不区分大小写），可选" },
                "limit": { "type": "integer", "description": "最多返回多少个文件，默认 500" }
              },
              "required": ["directory"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "describe_table",
            Title = "查看表结构",
            Description = "查看一个 DBC/DB2 的格式、BUILD、行数、每条记录字节数，以及每个字段的名字/类型/是否主键/注释/外键。改数据前先用它确认字段名。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string", "description": "DBC/DB2 文件完整路径" },
                "build": { "type": "string", "description": "可选，强制指定 BUILD（老格式没有 LayoutHash 时用）" }
              },
              "required": ["path"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "read_rows",
            Title = "查询行",
            Description = "按条件查询行数据。支持按 ID、任意列比较、包含/前缀匹配、in 列表；可只取部分列、分页、排序。返回 JSON。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "where": {
                  "type": "array",
                  "description": "条件列表，全部满足才算命中（AND）。op 支持 = != > >= < <= contains startswith endswith in notin empty notempty",
                  "items": {
                    "type": "object",
                    "properties": {
                      "column": { "type": "string" },
                      "op": { "type": "string" },
                      "value": { "description": "比较值；in/notin 用数组" }
                    },
                    "required": ["column", "op"]
                  }
                },
                "columns": { "type": "array", "items": { "type": "string" }, "description": "只返回这些列（可选）" },
                "orderBy": { "type": "string", "description": "排序列名，可选；加 - 前缀表示倒序，例如 \"-ID\"" },
                "offset": { "type": "integer", "description": "跳过多少行，默认 0" },
                "limit": { "type": "integer", "description": "最多返回多少行，默认 50，上限 1000" }
              },
              "required": ["path"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "get_row",
            Title = "按 ID 取一行",
            Description = "按 ID 取单行完整数据。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "id": { "description": "ID 值（数字或字符串）" }
              },
              "required": ["path", "id"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "update_rows",
            Title = "按条件改字段",
            Description = "把满足条件的行的指定字段改成新值。默认 dryRun=false 直接改内存（未落盘），改完需调用 save_table。建议先用 dryRun=true 看影响行数。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "where": { "type": "array", "items": { "type": "object" }, "description": "条件列表，规则同 read_rows；不允许为空（整表改请传 allowAll=true）" },
                "set": { "type": "object", "description": "列名 → 新值，例如 { \"Name_0\": \"火球术\" }" },
                "dryRun": { "type": "boolean", "description": "只统计不修改，默认 false" },
                "allowAll": { "type": "boolean", "description": "允许 where 为空时改整表（危险），默认 false" },
                "maxRows": { "type": "integer", "description": "命中行数超过它就拒绝执行，默认 5000" }
              },
              "required": ["path", "set"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "insert_row",
            Title = "新增一行",
            Description = "在表末尾（或开头）新增一行。未提供的列按类型填空。autoId=true 时若没给 ID 列，会自动取当前最大 ID + 1。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "values": { "type": "object", "description": "列名 → 值" },
                "position": { "type": "string", "enum": ["append", "prepend"], "description": "默认 append" },
                "autoId": { "type": "boolean", "description": "默认 true" }
              },
              "required": ["path", "values"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "delete_rows",
            Title = "按条件删行",
            Description = "删除满足条件的行（内存中，保存后生效）。where 为空时必须显式 allowAll=true。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "where": { "type": "array", "items": { "type": "object" } },
                "allowAll": { "type": "boolean", "description": "允许清空整表，默认 false" },
                "maxRows": { "type": "integer", "description": "默认 5000" }
              },
              "required": ["path"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "save_table",
            Title = "保存到磁盘",
            Description = "把内存中的修改写回文件（先备份为 .bak-时间戳，除非 createBackup=false）。可用 saveAs 另存为新文件。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "saveAs": { "type": "string", "description": "可选，另存路径" },
                "createBackup": { "type": "boolean", "description": "默认 true" }
              },
              "required": ["path"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "reload_table",
            Title = "丢弃改动并重新读取",
            Description = "关掉内存里的会话重新从磁盘读取，用于放弃未保存的修改或感知外部改动。",
            InputSchema = """
            { "type": "object", "properties": { "path": { "type": "string" } }, "required": ["path"] }
            """
        },
        new ToolDescriptor
        {
            Name = "list_open_tables",
            Title = "列出已打开的表",
            Description = "列出当前 MCP 会话里已打开、可能包含未保存修改的表。",
            InputSchema = """{ "type": "object", "properties": {} }"""
        },
        new ToolDescriptor
        {
            Name = "export_csv",
            Title = "导出 CSV",
            Description = "把表（可按条件过滤）导出成 CSV 文件，便于用 Excel 批量改或交给别的工具。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "outPath": { "type": "string", "description": "CSV 输出路径" },
                "where": { "type": "array", "items": { "type": "object" } }
              },
              "required": ["path", "outPath"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "compare_tables",
            Title = "比较两个 DBC/DB2",
            Description = "逐个 ID 比较两份表（或同一张表的新旧版本），返回新增/删除/修改行数、差异最多的列和明细。align 可选 id（默认）或 index。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "pathA": { "type": "string", "description": "基准文件（旧）" },
                "pathB": { "type": "string", "description": "对比文件（新）" },
                "align": { "type": "string", "enum": ["id", "index"], "description": "默认 id" },
                "maxRows": { "type": "integer", "description": "最多返回多少行差异明细，默认 50" },
                "buildA": { "type": "string" },
                "buildB": { "type": "string" }
              },
              "required": ["pathA", "pathB"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "inspect_wdbc_header",
            Title = "诊断 DBC 格式（表头 / 尾部）",
            Description = "诊断一个 .dbc/.db2 是不是“数据完好、格式坏了”：头部字段数、记录条数、记录长度、字符串块大小写错，或文件尾部有多余全零填充。返回 status（可修复/正常/无法自动修复）、修复方案 summary（改哪一项、从多少到多少）、校验依据 checks。",
            InputSchema = """
            { "type": "object", "properties": { "path": { "type": "string" } }, "required": ["path"] }
            """
        },
        new ToolDescriptor
        {
            Name = "fix_wdbc_header",
            Title = "修复 DBC 格式（不动数据）",
            Description = "修复格式损坏的 .dbc/.db2：只改文件头 20 字节（必要时截掉尾部全零填充），记录区和字符串块一个字节都不动，默认先备份 .bak。dryRun=true 只返回将要做的修改、不落盘；文件本来正常时返回 changed=false。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "path": { "type": "string" },
                "createBackup": { "type": "boolean", "description": "默认 true" },
                "dryRun": { "type": "boolean", "description": "只诊断返回方案，不修改文件，默认 false" }
              },
              "required": ["path"]
            }
            """
        },
        new ToolDescriptor
        {
            Name = "scan_wdbc_headers",
            Title = "批量诊断/修复 DBC 格式",
            Description = "扫描目录下所有 .dbc/.db2 的格式，列出可修复项（含修复方案）、无法自动修复项及原因、正常项数量；fix=true 时直接修复全部可修项（每个文件先备份 .bak）。",
            InputSchema = """
            {
              "type": "object",
              "properties": {
                "directory": { "type": "string" },
                "recursive": { "type": "boolean", "description": "默认 false" },
                "fix": { "type": "boolean", "description": "扫描后直接修复可修项，默认 false" }
              },
              "required": ["directory"]
            }
            """
        }
    };

    #endregion

    public void Dispose()
    {
        lock (gate)
        {
            foreach (var session in sessions.Values)
                session.Dispose();
            sessions.Clear();
        }
    }

    /// <summary>执行一个工具，返回给模型的文本（JSON）。异常统一收敛成 McpToolException。</summary>
    public string Invoke(string name, JsonObject arguments)
    {
        arguments ??= new JsonObject();
        lock (gate)
        {
            return name switch
            {
                "open_table" => OpenTable(arguments),
                "list_tables" => ListTables(arguments),
                "describe_table" => DescribeTable(arguments),
                "read_rows" => ReadRows(arguments),
                "get_row" => GetRow(arguments),
                "update_rows" => UpdateRows(arguments),
                "insert_row" => InsertRow(arguments),
                "delete_rows" => DeleteRows(arguments),
                "save_table" => SaveTable(arguments),
                "reload_table" => ReloadTable(arguments),
                "list_open_tables" => ListOpenTables(),
                "export_csv" => ExportCsv(arguments),
                "compare_tables" => CompareTables(arguments),
                "inspect_wdbc_header" => InspectHeader(arguments),
                "fix_wdbc_header" => FixHeader(arguments),
                "scan_wdbc_headers" => ScanHeaders(arguments),
                _ => throw new McpToolException($"没有这个工具：{name}。可用工具：{string.Join(", ", Tools.Select(t => t.Name))}")
            };
        }
    }

    #region 工具实现

    private string ListTables(JsonObject args)
    {
        var directory = RequireDirectory(args);
        var recursive = ArgBool(args, "recursive");
        var filter = ArgString(args, "nameFilter");
        var limit = ArgInt(args, "limit", 500, 1, 5000);

        var files = new List<string>();
        foreach (var pattern in new[] { "*.dbc", "*.db2", "*.adb" })
            files.AddRange(Directory.GetFiles(directory, pattern,
                recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly));

        var items = new List<object>();
        foreach (var file in files.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
        {
            if (!string.IsNullOrEmpty(filter) &&
                Path.GetFileName(file).IndexOf(filter, StringComparison.OrdinalIgnoreCase) < 0)
                continue;
            if (items.Count >= limit)
                break;

            var report = WdbcFormatRepair.Inspect(file);
            items.Add(new
            {
                path = file,
                name = Path.GetFileNameWithoutExtension(file),
                size = new FileInfo(file).Length,
                format = ReadMagic(file),
                rows = report.Rows,
                fields = report.Fields,
                recordSize = report.RecordSize,
                repairable = report.CanFix,
                repairNote = report.CanFix ? report.Summary : report.Reason
            });
        }

        return ToJson(new
        {
            directory,
            scanned = files.Count,
            returned = items.Count,
            hasDefinition = Directory.Exists(definitions.DefinitionsDirectory),
            tables = items
        });
    }

    private string DescribeTable(JsonObject args) => ToJson(DescribePayload(RequireSession(args)));

    private object DescribePayload(Session session)
    {
        var path = session.Table.FilePath;
        var header = WdbcFormatRepair.Inspect(path);
        var columns = session.Table.Columns.Select(c => new
        {
            name = c.Key,
            type = c.TypeLabel,
            isId = c.IsId,
            arrayIndex = c.IsArray ? c.ArrayIndex : (int?)null,
            dbType = c.DbType,
            verified = c.Verified,
            comment = string.IsNullOrEmpty(c.Comment) ? null : c.Comment,
            foreign = string.IsNullOrEmpty(c.ForeignTable) ? null : $"{c.ForeignTable}::{c.ForeignColumn}"
        }).ToList();

        return new
        {
            path,
            table = session.Table.TableName,
            format = session.Table.Format,
            build = session.Table.BuildString,
            rows = session.Table.RowCount,
            columnCount = columns.Count,
            recordSize = session.Table.RecordSize,
            definitionRecordSize = session.Table.DefinitionRecordSize,
            hasDefinition = !session.Table.IsGeneric,
            genericMode = session.Table.IsGeneric,
            genericReason = session.Table.UnresolvedReason,
            idColumn = session.Table.IdColumn?.Key,
            dirty = IsDirty(session),
            live = bridge != null,
            wdbcFormat = new
            {
                status = header.StatusText,
                repairable = header.CanFix,
                issue = header.CanFix ? header.IssueText : null,
                summary = header.CanFix ? header.Summary : header.Reason,
                declared = new { rows = header.Rows, fields = header.Fields, recordSize = header.RecordSize, stringSize = header.StringSize },
                proposed = header.CanFix
                    ? new
                    {
                        rows = header.NewRows, fields = header.NewFields, recordSize = header.NewRecordSize,
                        stringSize = header.NewStringSize, trimBytes = header.TrimBytes
                    }
                    : null,
                note = header.Status == WdbcFormatStatus.Healthy ? header.Reason : (header.CanFix ? header.IssueText : header.Reason)
            },
            columns
        };
    }

    /// <summary>打开/切换当前表。直连窗口时切换的是编辑器窗口里显示的文件；独立模式下只是把会话设为当前表（后续可省略 path）。</summary>
    private string OpenTable(JsonObject args)
    {
        var rawPath = ArgString(args, "path");
        var tableName = ArgString(args, "table");
        var build = ArgString(args, "build");

        if (rawPath == null && tableName == null)
        {
            // 不带参数：报告当前表（直连窗口时窗口没开文件就报错，方便 AI 知道下一步要 open_table）
            return ToJson(DescribePayload(RequireSession(args)));
        }

        var path = rawPath != null ? ExistingFile(rawPath) : ResolveTableName(tableName);

        if (bridge != null)
        {
            bridge.OpenDocument(path, build);
            return ToJson(DescribePayload(LiveSession()));
        }

        var session = OpenSession(path, build);
        return ToJson(DescribePayload(session));
    }

    private string ReadRows(JsonObject args)
    {
        var session = RequireSession(args);
        var filters = ParseFilters(args);
        var limit = ArgInt(args, "limit", 50, 1, 1000);
        var offset = ArgInt(args, "offset", 0, 0, int.MaxValue);
        var orderBy = ArgString(args, "orderBy");
        var projection = ArgStringList(args, "columns");

        IEnumerable<DataRow> rows = session.Data.Rows.Cast<DataRow>()
            .Where(r => r.RowState != DataRowState.Deleted);
        if (filters.Count > 0)
            rows = rows.Where(r => Matches(r, filters));

        var materialized = rows.ToList();

        if (!string.IsNullOrWhiteSpace(orderBy))
        {
            var desc = orderBy.StartsWith('-');
            var column = desc ? orderBy[1..] : orderBy;
            EnsureColumn(session, column);
            materialized = (desc
                    ? materialized.OrderByDescending(r => r[column], ValueComparer.Instance)
                    : materialized.OrderBy(r => r[column], ValueComparer.Instance))
                .ToList();
        }

        var selected = materialized.Skip(offset).Take(limit).ToList();
        var payload = selected.Select(r => RowToObject(session, r, projection)).ToList();

        return ToJson(new
        {
            path = session.Table.FilePath,
            matched = materialized.Count,
            offset,
            returned = payload.Count,
            dirty = IsDirty(session),
            rows = payload
        });
    }

    private string GetRow(JsonObject args)
    {
        var session = RequireSession(args);
        var idColumn = session.Table.IdColumn?.Key
                       ?? throw new McpToolException("这张表没有 ID 列，请用 read_rows 加条件查询。");
        var id = ArgString(args, "id") ?? throw new McpToolException("缺少 id。");

        var row = session.Data.Rows.Cast<DataRow>()
            .FirstOrDefault(r => r.RowState != DataRowState.Deleted &&
                                 string.Equals(Convert.ToString(r[idColumn], CultureInfo.InvariantCulture), id,
                                     StringComparison.Ordinal));
        if (row == null)
            throw new McpToolException($"没有找到 ID = {id} 的行。");

        return ToJson(new
        {
            path = session.Table.FilePath,
            idColumn,
            dirty = IsDirty(session),
            row = RowToObject(session, row, null)
        });
    }

    private string UpdateRows(JsonObject args)
    {
        var session = RequireSession(args);
        var set = args["set"] as JsonObject ?? throw new McpToolException("缺少 set（列名 → 新值）。");
        if (set.Count == 0)
            throw new McpToolException("set 不能为空。");

        var filters = ParseFilters(args);
        var allowAll = ArgBool(args, "allowAll");
        var dryRun = ArgBool(args, "dryRun");
        var maxRows = ArgInt(args, "maxRows", 5000, 1, 1_000_000);

        if (filters.Count == 0 && !allowAll)
            throw new McpToolException("where 为空会改到整张表，请给出条件，或显式传 allowAll=true。");

        var changes = new List<(string Column, Type Type)>();
        foreach (var pair in set)
        {
            var column = EnsureColumn(session, pair.Key);
            changes.Add((pair.Key, column.DataType));
        }

        var targets = session.Data.Rows.Cast<DataRow>()
            .Where(r => r.RowState != DataRowState.Deleted)
            .Where(r => filters.Count == 0 || Matches(r, filters))
            .ToList();

        if (targets.Count > maxRows)
            throw new McpToolException($"命中 {targets.Count} 行，超过 maxRows={maxRows}，已拒绝执行。" +
                                       "请缩小条件，或显式调大 maxRows。");

        var preview = new List<object>();
        foreach (var row in targets)
        {
            if (preview.Count < 10)
            {
                preview.Add(changes.ToDictionary(c => c.Column, c => new
                {
                    before = CellText(row[c.Column]),
                    after = CellText(CoerceNode(set[c.Column], c.Type))
                }));
            }

            if (dryRun)
                continue;

            foreach (var (column, type) in changes)
                row[column] = CoerceNode(set[column], type) ?? DBNull.Value;
        }

        if (!dryRun && targets.Count > 0)
        {
            session.Dirty = true;
            bridge?.NotifyEdited();
        }

        return ToJson(new
        {
            path = session.Table.FilePath,
            matched = targets.Count,
            updated = dryRun ? 0 : targets.Count,
            dryRun,
            dirty = IsDirty(session),
            columns = changes.Select(c => c.Column).ToList(),
            preview
        });
    }

    private string InsertRow(JsonObject args)
    {
        var session = RequireSession(args);
        var values = args["values"] as JsonObject ?? new JsonObject();
        var prepend = string.Equals(ArgString(args, "position"), "prepend", StringComparison.OrdinalIgnoreCase);
        var autoId = ArgBool(args, "autoId", true);

        var row = session.Data.NewRow();
        foreach (var column in session.Table.Columns)
        {
            if (values.TryGetPropertyValue(column.Key, out var node))
                row[column.Key] = CoerceNode(node, column.FieldType) ?? DBNull.Value;
            else
                row[column.Key] = column.FieldType == typeof(string) ? "" : DbTable.ConvertValue(null, column.FieldType);
        }

        var idColumn = session.Table.IdColumn;
        if (autoId && idColumn != null && !values.ContainsKey(idColumn.Key) &&
            idColumn.FieldType != typeof(string))
        {
            var max = session.Data.Rows.Cast<DataRow>()
                .Where(r => r.RowState != DataRowState.Deleted)
                .Select(r => ToLong(r[idColumn.Key]))
                .DefaultIfEmpty(0)
                .Max();
            row[idColumn.Key] = DbTable.ConvertValue(max + 1, idColumn.FieldType);
        }

        try
        {
            if (prepend)
            {
                session.Data.Rows.InsertAt(row, 0);
            }
            else
            {
                session.Data.Rows.Add(row);
            }
        }
        catch (Exception ex)
        {
            throw new McpToolException("插入失败（可能是 ID 重复或类型不符）：" + ex.Message);
        }

        session.Dirty = true;
        bridge?.NotifyEdited();
        return ToJson(new
        {
            path = session.Table.FilePath,
            inserted = true,
            rowId = idColumn != null ? CellText(row[idColumn.Key]) : null,
            rows = session.Data.Rows.Cast<DataRow>().Count(r => r.RowState != DataRowState.Deleted),
            dirty = IsDirty(session),
            row = RowToObject(session, row, null)
        });
    }

    private string DeleteRows(JsonObject args)
    {
        var session = RequireSession(args);
        var filters = ParseFilters(args);
        var allowAll = ArgBool(args, "allowAll");
        var maxRows = ArgInt(args, "maxRows", 5000, 1, 1_000_000);

        if (filters.Count == 0 && !allowAll)
            throw new McpToolException("where 为空会清空整表，请给出条件，或显式传 allowAll=true。");

        var targets = session.Data.Rows.Cast<DataRow>()
            .Where(r => r.RowState != DataRowState.Deleted)
            .Where(r => filters.Count == 0 || Matches(r, filters))
            .ToList();

        if (targets.Count > maxRows)
            throw new McpToolException($"命中 {targets.Count} 行，超过 maxRows={maxRows}，已拒绝执行。");

        var idColumn = session.Table.IdColumn?.Key;
        var removedIds = targets.Take(10).Select(r => idColumn != null ? CellText(r[idColumn]) : "?").ToList();
        foreach (var row in targets)
            session.Data.Rows.Remove(row);

        if (targets.Count > 0)
        {
            session.Dirty = true;
            bridge?.NotifyEdited();
        }

        return ToJson(new
        {
            path = session.Table.FilePath,
            deleted = targets.Count,
            sampleIds = removedIds,
            dirty = IsDirty(session),
            rows = session.Data.Rows.Cast<DataRow>().Count(r => r.RowState != DataRowState.Deleted)
        });
    }

private string SaveTable(JsonObject args)
    {
        var session = RequireSession(args);
        var saveAs = ArgString(args, "saveAs");
        var backup = ArgBool(args, "createBackup", true);

        if (bridge != null)
        {
            // 直连窗口：走窗口自己的保存（带备份、清撤销栈、刷新标题），界面立刻变成“已保存”
            SaveResult result;
            try
            {
                result = bridge.SaveDocument(saveAs, backup);
            }
            catch (McpToolException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new McpToolException("保存失败：" + ex.Message);
            }

            return ToJson(new
            {
                saved = true,
                path = result.Path,
                bytes = result.Bytes,
                rows = result.Rows,
                backup = result.Backup,
                live = true
            });
        }

        var sourcePath = session.Table.FilePath;
        var targetPath = string.IsNullOrWhiteSpace(saveAs) ? sourcePath : Path.GetFullPath(saveAs);

        string backupPath = null;
        if (backup && File.Exists(targetPath))
            backupPath = FileBackup.Create(targetPath);

        try
        {
            session.Table.Save(session.Data, targetPath);
        }
        catch (Exception ex)
        {
            throw new McpToolException("保存失败：" + ex.Message);
        }

        var size = new FileInfo(targetPath).Length;
        var rows = session.Data.Rows.Cast<DataRow>().Count(r => r.RowState != DataRowState.Deleted);

        // 保存后旧会话作废，后续调用重新从磁盘读（也顺手把 RowState 归零）
        sessions.Remove(sourcePath);
        session.Dispose();
        if (!string.Equals(targetPath, sourcePath, StringComparison.OrdinalIgnoreCase))
            sessions.Remove(targetPath);
        if (SamePath(activePath, sourcePath) || SamePath(activePath, targetPath))
            activePath = null;

        return ToJson(new
        {
            saved = true,
            path = targetPath,
            bytes = size,
            rows,
            backup = backupPath,
            live = false
        });
    }

    private string ReloadTable(JsonObject args)
    {
        if (bridge != null)
        {
            EnsureLiveTarget(args);
            try
            {
                bridge.ReloadDocument();
            }
            catch (McpToolException)
            {
                throw;
            }
            catch (Exception ex)
            {
                throw new McpToolException("重新读取失败：" + ex.Message);
            }

            var live = LiveSession();
            return ToJson(new
            {
                reloaded = true,
                live = true,
                path = live.Table.FilePath,
                rows = live.Table.RowCount,
                columns = live.Table.Columns.Count
            });
        }

        var path = ResolveSessionPath(args);
        if (sessions.TryGetValue(path, out var existing))
        {
            sessions.Remove(path);
            existing.Dispose();
        }

        var session = OpenSession(path, ArgString(args, "build"));
        return ToJson(new
        {
            reloaded = true,
            live = false,
            path = session.Table.FilePath,
            rows = session.Table.RowCount,
            columns = session.Table.Columns.Count
        });
    }

    private string ListOpenTables()
    {
        if (bridge != null)
        {
            var open = bridge.HasDocument && bridge.Table != null;
            var liveItem = open
                ? new
                {
                    path = bridge.CurrentPath,
                    table = bridge.Table.TableName,
                    format = bridge.Table.Format,
                    rows = bridge.Table.RowCount,
                    dirty = bridge.IsDirty,
                    current = true
                }
                : null;
            return ToJson(new
            {
                mode = "live",
                live = true,
                count = open ? 1 : 0,
                currentFile = open ? bridge.CurrentPath : null,
                dirty = open && bridge.IsDirty,
                tables = liveItem != null ? new object[] { liveItem } : Array.Empty<object>()
            });
        }

        var items = sessions.Values.Where(s => s.Data != null).Select(s => new
        {
            path = s.Table.FilePath,
            table = s.Table.TableName,
            format = s.Table.Format,
            rows = s.Table.RowCount,
            dirty = s.Dirty,
            current = SamePath(s.Table.FilePath, activePath)
        }).ToList();

        return ToJson(new { mode = "standalone", live = false, count = items.Count, tables = items });
    }

    private string ExportCsv(JsonObject args)
    {
        var session = RequireSession(args);
        var outPath = ArgString(args, "outPath") ??
                      throw new McpToolException("缺少 outPath。");
        outPath = Path.GetFullPath(outPath);

        var filters = ParseFilters(args);
        var rows = session.Data.Rows.Cast<DataRow>()
            .Where(r => r.RowState != DataRowState.Deleted)
            .Where(r => filters.Count == 0 || Matches(r, filters))
            .ToList();

        var copy = session.Data.Clone();
        foreach (var row in rows)
            copy.Rows.Add(row.ItemArray);

        Directory.CreateDirectory(Path.GetDirectoryName(outPath)!);
        CsvIO.Export(session.Table, copy, outPath, includeHeader: true);
        return ToJson(new { exported = true, path = outPath, rows = rows.Count });
    }

    private string CompareTables(JsonObject args)
    {
        var pathA = ResolveCompareSide(args, "pathA", "tableA", allowCurrent: true);
        var pathB = ResolveCompareSide(args, "pathB", "tableB", allowCurrent: false);
        var align = string.Equals(ArgString(args, "align"), "index", StringComparison.OrdinalIgnoreCase)
            ? DiffAlign.ByIndex
            : DiffAlign.ById;
        var maxRows = ArgInt(args, "maxRows", 50, 1, 5000);

        var report = TableComparer.Compare(pathA, pathB, definitions, ArgString(args, "buildA"),
            ArgString(args, "buildB"), new TableComparer.Options { Align = align });

        var changes = report.Rows.Take(maxRows).Select(r => new
        {
            kind = r.KindText,
            id = r.Id,
            indexA = r.IndexA,
            indexB = r.IndexB,
            cells = r.Cells.Select(c => new { column = c.Column, a = c.TextA, b = c.TextB }).ToList()
        }).ToList();

        return ToJson(new
        {
            headline = report.Headline,
            identical = report.Identical,
            a = new { path = report.A.Path, format = report.A.Format, rows = report.A.Rows, columns = report.A.Columns },
            b = new { path = report.B.Path, format = report.B.Format, rows = report.B.Rows, columns = report.B.Columns },
            align = align == DiffAlign.ById ? "id" : "index",
            added = report.AddedCount,
            removed = report.RemovedCount,
            modified = report.ModifiedCount,
            cellChanges = report.CellChangeCount,
            commonRows = report.CommonRows,
            columnsOnlyInA = report.ColumnsOnlyInA,
            columnsOnlyInB = report.ColumnsOnlyInB,
            topChangedColumns = report.ColumnChangeCounts.Take(15)
                .Select(kv => new { column = kv.Key, changes = kv.Value }).ToList(),
            returned = changes.Count,
            truncated = report.Rows.Count > changes.Count,
            changes
        });
    }

    private string InspectHeader(JsonObject args)
    {
        var path = ResolveTargetPath(args, "path");
        var report = WdbcFormatRepair.Inspect(path);
        return ToJson(new
        {
            path,
            format = report.Format ?? ReadMagic(path),
            status = report.StatusText,
            repairable = report.CanFix,
            canFix = report.CanFix,
            kind = report.Kind.ToString(),
            issue = report.CanFix ? report.IssueText : null,
            summary = report.CanFix ? report.Summary : report.Reason,
            reason = report.Reason,
            // 兼容旧字段
            rows = report.Rows,
            declaredFields = report.Fields,
            actualFields = report.NewFields,
            recordSize = report.RecordSize,
            stringSize = report.StringSize,
            declared = new { rows = report.Rows, fields = report.Fields, recordSize = report.RecordSize, stringSize = report.StringSize },
            proposed = report.CanFix
                ? new
                {
                    rows = report.NewRows, fields = report.NewFields, recordSize = report.NewRecordSize,
                    stringSize = report.NewStringSize, trimBytes = report.TrimBytes
                }
                : null,
            checks = report.Checks
        });
    }

    private string FixHeader(JsonObject args)
    {
        var path = ResolveTargetPath(args, "path");
        var backup = ArgBool(args, "createBackup", true);
        var dryRun = ArgBool(args, "dryRun");
        var before = WdbcFormatRepair.Inspect(path);
        if (!before.CanFix)
        {
            if (before.Status == WdbcFormatStatus.Healthy)
                return ToJson(new
                {
                    path, changed = false, status = before.StatusText, repairable = false,
                    summary = before.Reason, reason = before.Reason
                });
            throw new McpToolException($"这个文件无法自动修复：{before.Reason}");
        }

        if (dryRun)
            return ToJson(new
            {
                path, changed = false, dryRun = true, status = before.StatusText, repairable = true,
                issue = before.IssueText, summary = before.Summary,
                proposed = new
                {
                    rows = before.NewRows, fields = before.NewFields, recordSize = before.NewRecordSize,
                    stringSize = before.NewStringSize, trimBytes = before.TrimBytes
                },
                checks = before.Checks
            });

        var outcome = WdbcFormatRepair.Repair(path, backup);
        if (outcome.Changed)
            AfterDiskRewrite(path);

        return ToJson(new
        {
            path,
            changed = outcome.Changed,
            fixedHeader = outcome.Changed,
            status = outcome.After.StatusText,
            repairable = outcome.After.CanFix,
            repairs = outcome.Summaries,
            summary = outcome.SummaryText,
            declaredFields = outcome.Before.Fields,
            actualFields = outcome.After.NewFields,
            after = new
            {
                rows = outcome.After.Rows,
                fields = outcome.After.Fields,
                recordSize = outcome.After.RecordSize,
                stringSize = outcome.After.StringSize,
                fileLength = outcome.After.FileLength,
                status = outcome.After.StatusText,
                repairable = outcome.After.CanFix,
                note = outcome.After.CanFix ? outcome.After.Summary : outcome.After.Reason
            },
            backup = outcome.BackupPath
        });
    }

    private string ScanHeaders(JsonObject args)
    {
        var directory = RequireDirectory(args);
        var recursive = ArgBool(args, "recursive");
        var doFix = ArgBool(args, "fix");

        var reports = WdbcFormatRepair.Scan(directory, recursive);
        var fixable = reports.Where(r => r.CanFix).ToList();
        var normal = reports.Where(r => r.Status == WdbcFormatStatus.Healthy).ToList();
        var skipped = reports.Where(r => !r.CanFix && r.Status != WdbcFormatStatus.Healthy).ToList();

        var fixedItems = new List<object>();
        var failedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var fixedCount = 0;
        if (doFix)
        {
            foreach (var report in fixable)
            {
                try
                {
                    var outcome = WdbcFormatRepair.Repair(report.Path, true);
                    AfterDiskRewrite(report.Path);
                    if (outcome.Changed) fixedCount++;
                    fixedItems.Add(new
                    {
                        path = report.Path,
                        changed = outcome.Changed,
                        repairs = outcome.Summaries,
                        summary = outcome.SummaryText,
                        backup = outcome.BackupPath,
                        after = outcome.After.CanFix ? outcome.After.Summary : outcome.After.StatusText
                    });
                }
                catch (Exception ex)
                {
                    failedPaths.Add(report.Path);
                    fixedItems.Add(new { path = report.Path, error = ex.Message });
                }
            }
        }

        var remaining = doFix ? fixable.Where(r => failedPaths.Contains(r.Path)).ToList() : fixable;
        return ToJson(new
        {
            directory,
            recursive,
            scanned = reports.Count,
            repairable = fixable.Count,
            normal = normal.Count,
            skipped = skipped.Count,
            fixedCount,
            fixedItems,
            repairableFiles = remaining.Select(r => new { path = r.Path, issue = r.IssueText, summary = r.Summary }).ToList(),
            skippedFiles = skipped.Take(100).Select(r => new { path = r.Path, status = r.StatusText, reason = r.Reason }).ToList()
        });
    }

    #endregion

#region 会话与路径

    private bool IsDirty(Session session) => bridge != null ? bridge.IsDirty : session.Dirty;

    private static bool SamePath(string a, string b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b))
            return false;
        try
        {
            return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static bool NameMatches(string path, string stem) =>
        string.Equals(Path.GetFileNameWithoutExtension(path), stem, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 解析会话：直连窗口时就是窗口当前表（给了 path/table 就必须和窗口一致，否则提示去 open_table）；
    /// 独立模式按 path → table 表名 → 当前表（最近操作 / 唯一打开的表）的顺序找。
    /// </summary>
    private Session RequireSession(JsonObject args)
    {
        if (bridge != null)
        {
            EnsureLiveTarget(args);
            return LiveSession();
        }

        return OpenSession(ResolveSessionPath(args), ArgString(args, "build"));
    }

    private Session LiveSession()
    {
        if (!bridge.HasDocument || bridge.Table == null || bridge.Data == null)
            throw new McpToolException("编辑器窗口当前没有打开任何表。请先调用 open_table（{\"table\":\"表名\"} 或 {\"path\":\"完整路径\"}），" +
                                       "或者让用户在窗口里打开一个 .dbc / .db2 文件。");
        return new Session { Table = bridge.Table, Data = bridge.Data, Build = bridge.CurrentBuild, Dirty = bridge.IsDirty };
    }

    /// <summary>直连窗口时校验参数里指定的 path / table 就是窗口当前打开的表。</summary>
    private void EnsureLiveTarget(JsonObject args)
    {
        var path = ArgString(args, "path");
        var table = ArgString(args, "table");
        if (path == null && table == null)
            return;

        var live = bridge.CurrentPath;
        var wanted = path != null ? Path.GetFullPath(path) : ResolveTableName(table);
        if (SamePath(wanted, live))
            return;

        if (live == null)
            throw new McpToolException($"编辑器窗口当前没有打开任何表，不是 {Path.GetFileName(wanted)}。请先调用 open_table。");

        throw new McpToolException(
            $"编辑器窗口当前打开的是 {Path.GetFileName(live)}（{live}），不是 {Path.GetFileName(wanted)}。" +
            "要操作别的表请先调用 open_table（会自动切换窗口里的文件）；或者省略 path/table 直接操作当前表。");
    }

    /// <summary>独立模式：确定这次调用操作哪张表（path → table → 当前表）。</summary>
    private string ResolveSessionPath(JsonObject args)
    {
        var path = ArgString(args, "path");
        if (path != null)
            return ExistingFile(path);

        var table = ArgString(args, "table");
        if (table != null)
            return ResolveTableName(table);

        if (activePath != null && sessions.TryGetValue(activePath, out var active) && active.Data != null)
            return activePath;

        var opened = sessions.Where(kv => kv.Value.Data != null).Select(kv => kv.Key).ToList();
        if (opened.Count == 1)
            return opened[0];
        if (opened.Count == 0)
            throw new McpToolException("现在没有当前表：请先 open_table（或 describe_table）并传 path（完整路径）或 table（表名，如 \"Achievement\"）。");
        throw new McpToolException("同时打开了多张表（" + string.Join("、", opened.Select(Path.GetFileName)) +
                                   "），请用 path 或 table 指定这一次操作哪一张。");
    }

    /// <summary>某个文件参数：path → table 表名 → 当前表（可省略）。用于 inspect / fix header 这类允许省略路径的工具。</summary>
    private string ResolveTargetPath(JsonObject args, string pathName)
    {
        var path = ArgString(args, pathName);
        if (path != null)
            return ExistingFile(path);

        var table = ArgString(args, "table");
        if (table != null)
            return ResolveTableName(table);

        if (bridge != null)
        {
            if (bridge.CurrentPath != null)
                return bridge.CurrentPath;
            throw new McpToolException("编辑器窗口当前没有打开任何表，请传 path 或 table 表名。");
        }

        return ResolveSessionPath(args);
    }

    /// <summary>compare_tables 的一侧：pathX → tableX 表名 →（A 侧可）当前表。</summary>
    private string ResolveCompareSide(JsonObject args, string pathName, string tableName, bool allowCurrent)
    {
        var path = ArgString(args, pathName);
        if (path != null)
            return ExistingFile(path);

        var table = ArgString(args, tableName);
        if (table != null)
            return ResolveTableName(table);

        if (!allowCurrent)
            throw new McpToolException($"缺少 {pathName}（对比文件）或 {tableName}（对比表名）。例如：{{\"{pathName}\":\"D:\\\\...\\\\Spell.dbc\"}}。");

        return ResolveTargetPath(args, pathName);
    }

    /// <summary>按表名/文件名找文件：当前表 → 已打开会话 → 最近打开 → 默认目录（表名.dbc / .db2）。</summary>
    private string ResolveTableName(string raw)
    {
        var trimmed = raw.Trim().Trim('"');
        if (Path.IsPathRooted(trimmed))
            return ExistingFile(trimmed);

        if (trimmed.Contains('\\') || trimmed.Contains('/'))
        {
            if (File.Exists(trimmed))
                return Path.GetFullPath(trimmed);
            if (!string.IsNullOrEmpty(defaultDirectory))
            {
                var combined = Path.Combine(defaultDirectory, trimmed);
                if (File.Exists(combined))
                    return Path.GetFullPath(combined);
            }
            throw new McpToolException($"文件不存在：{trimmed}（相对路径按默认目录 {defaultDirectory ?? "(无)"} 解析）");
        }

        var stem = Path.GetFileNameWithoutExtension(trimmed);

        // 1) 窗口当前表
        if (bridge?.CurrentPath != null && NameMatches(bridge.CurrentPath, stem))
            return bridge.CurrentPath;

        // 2) 已打开的会话
        var open = sessions.Keys.FirstOrDefault(k => NameMatches(k, stem));
        if (open != null)
            return open;

        // 3) 最近打开的文件
        foreach (var recent in recentFiles)
        {
            if (!string.IsNullOrEmpty(recent) && File.Exists(recent) && NameMatches(recent, stem))
                return Path.GetFullPath(recent);
        }

        // 4) 默认目录（当前表所在目录 / 上次打开目录）里找同名 .dbc / .db2 / .adb
        var dirs = new List<string>();
        if (!string.IsNullOrEmpty(defaultDirectory) && Directory.Exists(defaultDirectory))
            dirs.Add(defaultDirectory);
        if (bridge?.CurrentPath != null)
        {
            var currentDir = Path.GetDirectoryName(bridge.CurrentPath);
            if (!string.IsNullOrEmpty(currentDir) && Directory.Exists(currentDir))
                dirs.Add(currentDir);
        }

        var hits = new List<string>();
        foreach (var dir in dirs.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            foreach (var ext in new[] { ".dbc", ".db2", ".adb" })
            {
                var candidate = Path.Combine(dir, stem + ext);
                if (File.Exists(candidate))
                    hits.Add(Path.GetFullPath(candidate));
            }
        }

        hits = hits.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (hits.Count == 1)
            return hits[0];
        if (hits.Count > 1)
            throw new McpToolException($"表名 {stem} 找到多个同名文件：{string.Join("；", hits)}。请改用 path 传完整路径。");

        var searched = dirs.Count > 0 ? string.Join("、", dirs) : "(没有默认目录：还没打开过文件)";
        throw new McpToolException(
            $"找不到表 \"{raw}\"：它不是当前打开的表/已打开的表/最近打开的文件，在默认目录 {searched} 里也没找到 {stem}.dbc / {stem}.db2。" +
            "请改用 path 传完整路径，或用 list_tables 查看目录里有哪些表。");
    }

    private string ExistingFile(string path)
    {
        path = Path.GetFullPath(path);
        if (!File.Exists(path))
            throw new McpToolException($"文件不存在：{path}");
        return path;
    }

    private Session OpenSession(string path, string build)
    {
        if (sessions.TryGetValue(path, out var existing))
        {
            // 已释放的会话不能再用（例如被 save_table 换掉过），顺手清掉重新开
            if (existing.Data != null)
            {
                activePath = path;
                return existing;
            }
            sessions.Remove(path);
            existing.Dispose();
        }

        DbTable table;
        try
        {
            table = DbTable.Open(path, definitions, build);
        }
        catch (DefinitionNotFoundException ex) when (ex.DbdExists)
        {
            throw new McpToolException(
                $"无法判断 {Path.GetFileName(path)} 的版本（老格式没有 LayoutHash）。" +
                $"请传 build 参数，例如 build=\"{ex.TableName}\" 对应的 3.3.5 客户端版本号 12340。");
        }
        catch (Exception ex)
        {
            throw new McpToolException($"打开失败：{ex.Message}");
        }

        var data = table.CreateDataTable();
        var session = new Session { Table = table, Data = data, Build = build };
        sessions[path] = session;
        activePath = path;
        return session;
    }

    /// <summary>磁盘上的文件被改写（修表头）之后：丢掉旧会话；如果它就是窗口当前表，让窗口重新载入。</summary>
    private void AfterDiskRewrite(string path)
    {
        if (sessions.TryGetValue(path, out var session))
        {
            sessions.Remove(path);
            session.Dispose();
        }

        if (SamePath(activePath, path))
            activePath = null;

        if (bridge != null && SamePath(path, bridge.CurrentPath))
        {
            try
            {
                bridge.ReloadDocument();
            }
            catch (Exception ex)
            {
                throw new McpToolException("文件已修复，但编辑器窗口重新载入失败：" + ex.Message);
            }
        }
    }

    private string RequireDirectory(JsonObject args)
    {
        var directory = ArgString(args, "directory");
        if (directory == null)
        {
            if (bridge != null)
            {
                if (!string.IsNullOrEmpty(bridge.DefaultDirectory) && Directory.Exists(bridge.DefaultDirectory))
                    directory = bridge.DefaultDirectory;
            }
            else if (activePath != null)
            {
                directory = Path.GetDirectoryName(activePath);
            }
            else if (!string.IsNullOrEmpty(defaultDirectory) && Directory.Exists(defaultDirectory))
            {
                directory = defaultDirectory;
            }

            if (directory == null)
                throw new McpToolException("缺少参数 directory，而且现在没有可用的默认目录（还没打开过文件）。请传 directory，或先 open_table / 在窗口里打开一个文件。");
        }

        directory = Path.GetFullPath(directory);
        if (!Directory.Exists(directory))
            throw new McpToolException($"目录不存在：{directory}");
        return directory;
    }

    private static string ReadMagic(string path)
    {
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var buffer = new byte[4];
            return stream.Read(buffer, 0, 4) == 4 ? Encoding.ASCII.GetString(buffer) : "?";
        }
        catch
        {
            return "?";
        }
    }

    #endregion

    #region 过滤与取值

    private sealed class Filter
    {
        public string Column;
        public string Op;
        public JsonNode Value;
        public List<object> List;
    }

    private List<Filter> ParseFilters(JsonObject args)
    {
        var filters = new List<Filter>();
        if (args["where"] is not JsonArray array)
            return filters;

        foreach (var node in array)
        {
            if (node is not JsonObject item)
                throw new McpToolException("where 里的每一项必须是 {column, op, value}。");
            var column = item["column"]?.ToString();
            var op = item["op"]?.ToString();
            if (string.IsNullOrWhiteSpace(column) || string.IsNullOrWhiteSpace(op))
                throw new McpToolException("where 里缺少 column 或 op。");

            var filter = new Filter { Column = column, Op = op.Trim().ToLowerInvariant(), Value = item["value"] };
            if (filter.Op is "in" or "notin")
            {
                if (item["value"] is not JsonArray values)
                    throw new McpToolException($"op={filter.Op} 的 value 必须是数组。");
                filter.List = values.Select(v => ToClr(v)).ToList();
            }
            else if (filter.Op is not ("empty" or "notempty") && item["value"] == null)
            {
                throw new McpToolException($"op={filter.Op} 需要 value。");
            }

            filters.Add(filter);
        }

        return filters;
    }

    private bool Matches(DataRow row, List<Filter> filters)
    {
        foreach (var filter in filters)
        {
            if (!row.Table.Columns.Contains(filter.Column))
                throw new McpToolException($"没有这一列：{filter.Column}");
            var value = row[filter.Column];
            if (value is DBNull)
                value = null;

            var ok = filter.Op switch
            {
                "empty" => value == null || (value is string s0 && s0.Length == 0),
                "notempty" => value != null && !(value is string s1 && s1.Length == 0),
                "contains" => (CellText(value) ?? "").Contains(ToText(filter.Value), StringComparison.OrdinalIgnoreCase),
                "startswith" => (CellText(value) ?? "").StartsWith(ToText(filter.Value), StringComparison.OrdinalIgnoreCase),
                "endswith" => (CellText(value) ?? "").EndsWith(ToText(filter.Value), StringComparison.OrdinalIgnoreCase),
                "in" => filter.List.Any(v => ValuesEqual(value, v)),
                "notin" => !filter.List.Any(v => ValuesEqual(value, v)),
                _ => CompareValues(value, ToClr(filter.Value), filter.Op)
            };

            if (!ok)
                return false;
        }

        return true;
    }

    private static bool CompareValues(object left, object right, string op)
    {
        if (op is "=" or "==")
            return ValuesEqual(left, right);
        if (op == "!=")
            return !ValuesEqual(left, right);

        var comparison = Compare(left, right);
        return op switch
        {
            ">" => comparison > 0,
            ">=" => comparison >= 0,
            "<" => comparison < 0,
            "<=" => comparison <= 0,
            _ => throw new McpToolException($"不支持的比较符：{op}")
        };
    }

    private static int Compare(object left, object right)
    {
        if (left == null)
            return right == null ? 0 : -1;
        if (right == null)
            return 1;
        if (IsNumeric(left) && IsNumeric(right))
        {
            try
            {
                return Convert.ToDecimal(left, CultureInfo.InvariantCulture)
                    .CompareTo(Convert.ToDecimal(right, CultureInfo.InvariantCulture));
            }
            catch
            {
                // 溢出时退回字符串比较
            }
        }

        return string.Compare(CellText(left), CellText(right), StringComparison.OrdinalIgnoreCase);
    }

    private static bool ValuesEqual(object left, object right)
    {
        if (left == null && right == null)
            return true;
        if (left == null || right == null)
            return false;
        if (IsNumeric(left) && IsNumeric(right))
        {
            try
            {
                return Convert.ToDecimal(left, CultureInfo.InvariantCulture) ==
                       Convert.ToDecimal(right, CultureInfo.InvariantCulture);
            }
            catch
            {
            }
        }
        if (left is string || right is string)
            return string.Equals(CellText(left), CellText(right), StringComparison.OrdinalIgnoreCase);
        return left.Equals(right);
    }

    private static bool IsNumeric(object value) =>
        value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;

    private DataColumn EnsureColumn(Session session, string name)
    {
        var column = session.Data.Columns[name];
        if (column == null)
            throw new McpToolException($"没有这一列：{name}。可用列：" +
                                       string.Join(", ", session.Data.Columns.Cast<DataColumn>().Select(c => c.ColumnName)));
        return column;
    }

    private object CoerceNode(JsonNode node, Type type)
    {
        var clr = ToClr(node);
        if (clr == null)
            return type == typeof(string) ? string.Empty : Activator.CreateInstance(type);
        try
        {
            return DbTable.ConvertValue(clr, type);
        }
        catch (Exception ex)
        {
            throw new McpToolException($"值 \"{clr}\" 无法转换成 {type.Name}：{ex.Message}");
        }
    }

    private static object ToClr(JsonNode node)
    {
        if (node == null)
            return null;
        if (node is JsonArray array)
            return array.Select(ToClr).ToList();
        if (node is JsonObject obj)
            return obj.ToDictionary(kv => kv.Key, kv => ToClr(kv.Value));

        var value = node.AsValue();
        if (value.TryGetValue<string>(out var text))
            return text;
        if (value.TryGetValue<bool>(out var flag))
            return flag;
        if (value.TryGetValue<long>(out var number))
            return number;
        if (value.TryGetValue<double>(out var real))
            return real;
        if (value.TryGetValue<decimal>(out var dec))
            return dec;
        return node.ToJsonString();
    }

    private static string ArgString(JsonObject args, string name)
    {
        var node = args[name];
        if (node == null)
            return null;
        var text = ToClr(node)?.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private static int ArgInt(JsonObject args, string name, int fallback, int min, int max)
    {
        var node = args[name];
        if (node == null)
            return fallback;
        try
        {
            var value = Convert.ToInt32(ToClr(node), CultureInfo.InvariantCulture);
            return Math.Clamp(value, min, max);
        }
        catch
        {
            throw new McpToolException($"参数 {name} 必须是整数。");
        }
    }

    private static bool ArgBool(JsonObject args, string name, bool fallback = false)
    {
        var node = args[name];
        if (node == null)
            return fallback;
        try
        {
            var value = ToClr(node);
            return value is bool b ? b : Convert.ToBoolean(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return fallback;
        }
    }

    private static List<string> ArgStringList(JsonObject args, string name)
    {
        if (args[name] is not JsonArray array)
            return null;
        return array.Select(n => n?.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList();
    }

    #endregion

    #region 输出

    private static Dictionary<string, object> RowToObject(Session session, DataRow row, List<string> projection)
    {
        var result = new Dictionary<string, object>();
        foreach (var column in session.Table.Columns)
        {
            if (projection != null && !projection.Contains(column.Key, StringComparer.OrdinalIgnoreCase))
                continue;
            var value = row[column.Key];
            result[column.Key] = value is DBNull ? null : value;
        }
        return result;
    }

    private static string ToText(JsonNode node) => CellText(ToClr(node));

    private static string CellText(object value)
    {
        if (value == null || value is DBNull)
            return "";
        return value switch
        {
            float f => f.ToString("0.#####", CultureInfo.InvariantCulture),
            double d => d.ToString("0.#####", CultureInfo.InvariantCulture),
            IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString()
        };
    }

    private static long ToLong(object value)
    {
        try
        {
            return value == null || value is DBNull ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
        }
        catch
        {
            return 0;
        }
    }

    private static string ToJson(object payload) => JsonSerializer.Serialize(payload, JsonOut);

    private sealed class ValueComparer : IComparer<object>
    {
        public static readonly ValueComparer Instance = new();

        public int Compare(object x, object y)
        {
            if (x is DBNull)
                x = null;
            if (y is DBNull)
                y = null;
            return McpTools.Compare(x, y);
        }
    }

    #endregion
}