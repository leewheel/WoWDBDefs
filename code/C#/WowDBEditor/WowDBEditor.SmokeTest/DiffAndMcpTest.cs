using System.Data;
using System.Globalization;
using System.Text.Json.Nodes;
using WowDBEditor.Core;
using WowDBEditor.Core.Diff;
using WowDBEditor.Core.Mcp;

namespace WowDBEditor.SmokeTest;

/// <summary>表比较 + MCP 工具集的端到端验证（都用真实 DBC 数据）。</summary>
public static class DiffAndMcpTest
{
    public static void Run(string samplePath, string definitionsDir, string workDir)
    {
        var definitions = new DefinitionService(definitionsDir);
        var idSuffix = Guid.NewGuid().ToString("N")[..6];
        // 文件名必须和表名一致，否则打不开定义（会退回原始数值模式），所以各自放一个子目录
        var dirA = Path.Combine(workDir, "diffA_" + idSuffix);
        var dirB = Path.Combine(workDir, "diffB_" + idSuffix);
        Directory.CreateDirectory(dirA);
        Directory.CreateDirectory(dirB);
        var pathA = Path.Combine(dirA, Path.GetFileName(samplePath));
        var pathB = Path.Combine(dirB, Path.GetFileName(samplePath));
        File.Copy(samplePath, pathA, true);
        File.Copy(samplePath, pathB, true);

        // 先造出 B：改一个字段、删一行、加一行
        string changedColumn;
        string changedValue;
        object firstId;
        object deletedId;
        long addedId;

        using (var table = DbTable.Open(pathB, definitions))
        {
            var data = table.CreateDataTable();
            var idKey = table.IdColumn?.Key ?? throw new Exception("样本表没有 ID 列");

            changedColumn = table.Columns.First(c => !c.IsId && c.FieldType == typeof(string)).Key;
            changedValue = "MCP_DIFF_" + idSuffix;
            firstId = data.Rows[0][idKey];

            // 先算最大 ID 再删最后一行：新行 ID 用 max+1，避免和删掉的 ID 撞上（撞上会被当成“修改”）
            var maxId = data.Rows.Cast<DataRow>().Select(r => Convert.ToInt64(r[idKey], CultureInfo.InvariantCulture))
                .DefaultIfEmpty(0).Max();

            data.Rows[0][changedColumn] = changedValue;

            var last = data.Rows[data.Rows.Count - 1];
            deletedId = last[idKey];
            data.Rows.Remove(last);

            addedId = maxId + 1;
            var row = data.NewRow();
            foreach (var column in table.Columns)
                row[column.Key] = column.FieldType == typeof(string)
                    ? (object)("ADDED_" + idSuffix)
                    : Activator.CreateInstance(column.FieldType);
            row[idKey] = DbTable.ConvertValue(addedId, table.IdColumn.FieldType);
            data.Rows.Add(row);

            table.Save(data, pathB);
        }

        // 1) 同一个文件比较：必须完全一致
        var same = TableComparer.Compare(pathA, pathA, definitions);
        Require(same.Identical, "同一文件比较应判为一致，实际：" + same.Headline);
        Require(same.CellChangeCount == 0, "同一文件比较不应有字段差异");

        // 2) A vs B：1 改 1 删 1 增
        var diff = TableComparer.Compare(pathA, pathB, definitions);
        Require(diff.AddedCount == 1, $"新增行数应为 1，实际 {diff.AddedCount}");
        Require(diff.RemovedCount == 1, $"删除行数应为 1，实际 {diff.RemovedCount}");
        Require(diff.ModifiedCount == 1, $"修改行数应为 1，实际 {diff.ModifiedCount}");
        Require(diff.CellChangeCount == 1, $"字段差异应为 1 处，实际 {diff.CellChangeCount}");

        var modified = diff.Rows.Single(r => r.Kind == RowDiffKind.Modified);
        Require(modified.Cells[0].Column == changedColumn, "差异列不对：" + modified.Cells[0].Column);
        Require(modified.Cells[0].TextB == changedValue, "B 侧新值不对：" + modified.Cells[0].TextB);
        Require(diff.Rows.Single(r => r.Kind == RowDiffKind.Removed).Id ==
                Convert.ToString(deletedId, CultureInfo.InvariantCulture), "删除行的 ID 不对");
        Require(diff.Rows.Single(r => r.Kind == RowDiffKind.Added).Id ==
                Convert.ToString(addedId, CultureInfo.InvariantCulture), "新增行的 ID 不对");

        var text = diff.ToText();
        var csv = diff.ToCsv();
        Require(text.Contains("新增 1 行"), "报告文本缺少汇总");
        Require(csv.Split('\n').Length >= 3, "CSV 报告行数不足");

        // 3) 按行序对齐也必须能跑通（B 删了一行，后面的行会整体错位，这里只验证不抛异常）
        var byIndex = TableComparer.Compare(pathA, pathB, definitions, null, null,
            new TableComparer.Options { Align = DiffAlign.ByIndex });
        Require(byIndex.Rows.Count > 0, "按行序对齐应能发现差异");

        // 4) 一边没有定义（原始数值模式）时也不能崩：负数字段曾经把默认值判断搞崩过
        var genericDir = Path.Combine(workDir, "diffGeneric_" + idSuffix);
        Directory.CreateDirectory(genericDir);
        var genericPath = Path.Combine(genericDir,
            Path.GetFileNameWithoutExtension(samplePath) + "_generic" + Path.GetExtension(samplePath));
        File.Copy(samplePath, genericPath, true);
        var mixed = TableComparer.Compare(pathA, genericPath, definitions);
        Require(mixed.ColumnsOnlyInA.Count > 0, "无定义一侧应被识别为列不一致");
        Require(mixed.Rows.Count > 0, "无定义对比应至少列出有数据的行");

        Console.WriteLine($"  比较引擎 OK（改 1 / 删 1 / 增 1，报告 {text.Length} 字符）");

        RunMcp(pathA, pathB, definitionsDir, workDir, changedColumn, changedValue, firstId, idSuffix);
    }

    private static void RunMcp(string pathA, string pathB, string definitionsDir, string workDir, string column,
        string newValue, object firstId, string idSuffix)
    {
        var definitions = new DefinitionService(definitionsDir);
        using var tools = new McpTools(definitionsDir);

        // describe_table
        var described = Call(tools, "describe_table", new JsonObject { ["path"] = pathA });
        Require(described.Contains("\"columns\""), "describe_table 没返回列信息");
        Require(described.Contains("\"idColumn\""), "describe_table 没返回 ID 列");

        // read_rows：分页与投影
        var page = Call(tools, "read_rows", new JsonObject
        {
            ["path"] = pathA,
            ["limit"] = 3,
            ["columns"] = new JsonArray("ID")
        });
        var pageNode = JsonNode.Parse(page)!;
        Require((int)pageNode["returned"]! == 3, "read_rows 应返回 3 行");
        Require(pageNode["rows"]![0]!.AsObject().Count == 1, "columns 投影未生效");

        // update_rows：先 dryRun，再真改
        var where = new JsonArray(new JsonObject
        {
            ["column"] = "ID",
            ["op"] = "=",
            ["value"] = Convert.ToInt64(firstId, CultureInfo.InvariantCulture)
        });

        var dry = JsonNode.Parse(Call(tools, "update_rows", new JsonObject
        {
            ["path"] = pathA,
            ["where"] = where.DeepClone(),
            ["set"] = new JsonObject { [column] = newValue },
            ["dryRun"] = true
        }))!;
        Require((int)dry["matched"]! == 1, "dryRun 应命中 1 行");
        Require((int)dry["updated"]! == 0, "dryRun 不应真的改");

        var applied = JsonNode.Parse(Call(tools, "update_rows", new JsonObject
        {
            ["path"] = pathA,
            ["where"] = where.DeepClone(),
            ["set"] = new JsonObject { [column] = newValue }
        }))!;
        Require((int)applied["updated"]! == 1, "update_rows 应改 1 行");
        Require((bool)applied["dirty"]!, "update_rows 后应标记为脏");

        // 安全阀：没有 where 不允许整表改
        var blocked = CallExpectError(tools, "update_rows", new JsonObject
        {
            ["path"] = pathA,
            ["set"] = new JsonObject { [column] = "X" }
        });
        Require(blocked.Contains("allowAll"), "整表改应被拒绝并提示 allowAll");

        // 不存在的列要报错
        var badColumn = CallExpectError(tools, "update_rows", new JsonObject
        {
            ["path"] = pathA,
            ["where"] = where.DeepClone(),
            ["set"] = new JsonObject { ["NoSuchColumn"] = 1 }
        });
        Require(badColumn.Contains("没有这一列"), "未知列应报错");

        // 保存并验证落盘（同样要放在与表名同名的目录里）
        var savedDir = Path.Combine(workDir, "mcpSaved_" + idSuffix);
        Directory.CreateDirectory(savedDir);
        var savedPath = Path.Combine(savedDir, Path.GetFileName(pathA));
        File.Copy(pathA, savedPath, true);
        var beforeBackupCount = Directory.GetFiles(savedDir, Path.GetFileName(savedPath) + ".bak-*").Length;
        var saveResult = JsonNode.Parse(Call(tools, "save_table", new JsonObject
        {
            ["path"] = pathA,
            ["saveAs"] = savedPath
        }))!;
        Require((bool)saveResult["saved"]!, "save_table 未成功");

        using (var reopened = DbTable.Open(savedPath, definitions))
        {
            var data = reopened.CreateDataTable();
            var idKey = reopened.IdColumn.Key;
            var row = data.Rows.Cast<DataRow>().First(r =>
                Convert.ToString(r[idKey], CultureInfo.InvariantCulture) ==
                Convert.ToString(firstId, CultureInfo.InvariantCulture));
            Require(Convert.ToString(row[column], CultureInfo.InvariantCulture) == newValue,
                "保存后回读的值不对：" + row[column]);
        }

        // save_table 在同一路径上必须生成备份
        var backupBefore = Directory.GetFiles(savedDir, Path.GetFileName(savedPath) + ".bak-*").Length;
        Call(tools, "save_table", new JsonObject { ["path"] = pathA, ["saveAs"] = savedPath });
        var backupAfter = Directory.GetFiles(savedDir, Path.GetFileName(savedPath) + ".bak-*").Length;
        Require(backupAfter > backupBefore, "同路径保存应自动生成 .bak 备份");
        _ = beforeBackupCount;

        // insert_row / delete_rows
        var inserted = JsonNode.Parse(Call(tools, "insert_row", new JsonObject
        {
            ["path"] = pathA,
            ["values"] = new JsonObject { [column] = "INSERTED_" + idSuffix }
        }))!;
        Require((bool)inserted["inserted"]!, "insert_row 失败");
        var insertedId = inserted["rowId"]!.ToString();

        var deleted = JsonNode.Parse(Call(tools, "delete_rows", new JsonObject
        {
            ["path"] = pathA,
            ["where"] = new JsonArray(new JsonObject
            {
                ["column"] = "ID", ["op"] = "=", ["value"] = long.Parse(insertedId)
            })
        }))!;
        Require((int)deleted["deleted"]! == 1, "delete_rows 应删掉刚插入的行");

        // 丢弃改动
        var reloaded = JsonNode.Parse(Call(tools, "reload_table", new JsonObject { ["path"] = pathA }))!;
        Require((bool)reloaded["reloaded"]!, "reload_table 失败");
        var opened = JsonNode.Parse(Call(tools, "list_open_tables", new JsonObject()))!;
        Require(!opened.ToJsonString().Contains("\"dirty\":true"), "重载后不应还有脏表");

        // 比较工具
        var compared = JsonNode.Parse(Call(tools, "compare_tables", new JsonObject
        {
            ["pathA"] = pathB,
            ["pathB"] = savedPath,
            ["maxRows"] = 5
        }))!;
        Require(compared["headline"] != null, "compare_tables 缺少汇总");
        Require(compared["changes"] is JsonArray, "compare_tables 缺少明细");

        // 表头检查
        var header = JsonNode.Parse(Call(tools, "inspect_wdbc_header", new JsonObject { ["path"] = pathA }))!;
        Require(header["declaredFields"] != null, "inspect_wdbc_header 缺字段");

        // 目录列表
        var listed = JsonNode.Parse(Call(tools, "list_tables", new JsonObject
        {
            ["directory"] = workDir,
            ["recursive"] = true,
            ["nameFilter"] = Path.GetFileNameWithoutExtension(pathA)
        }))!;
        Require((int)listed["returned"]! >= 1, "list_tables 没列出测试文件");

        // 协议层：initialize / tools/list / tools/call
        using var dispatcher = new McpDispatcher(new McpTools(definitionsDir));
        var init = dispatcher.Handle("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-06-18","clientInfo":{"name":"smoke","version":"1"}}}""");
        Require(init != null && init.Contains("protocolVersion"), "initialize 响应异常");
        var list = dispatcher.Handle("""{"jsonrpc":"2.0","id":2,"method":"tools/list"}""");
        Require(list != null && list.Contains("update_rows") && list.Contains("compare_tables"), "tools/list 缺少工具");
        var call = dispatcher.Handle(new JsonObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = 3,
            ["method"] = "tools/call",
            ["params"] = new JsonObject
            {
                ["name"] = "read_rows",
                ["arguments"] = new JsonObject { ["path"] = pathA, ["limit"] = 1 }
            }
        }.ToJsonString());
        Require(call != null && call.Contains("\"isError\":false"), "tools/call 失败：" + call);
        var notification = dispatcher.Handle("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        Require(notification == null, "通知类消息不应有响应");
        var ping = dispatcher.Handle("""{"jsonrpc":"2.0","id":9,"method":"ping"}""");
        Require(ping != null && ping.Contains("result"), "ping 响应异常");

        Console.WriteLine($"  MCP 工具 OK（15 个工具，读 / 改 / 存 / 比较 / 表头 / 协议往返）");
    }

    private static string Call(McpTools tools, string name, JsonObject args) => tools.Invoke(name, args);

    private static string CallExpectError(McpTools tools, string name, JsonObject args)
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