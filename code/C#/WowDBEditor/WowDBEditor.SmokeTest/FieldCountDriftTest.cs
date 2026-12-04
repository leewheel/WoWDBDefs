// By leewheel 20261204 字段数写错的表（如 COA VanityCollection.dbc：头写 76 列、实际 77 列）
// 必须能打开，并且保存后头部字段数要修正为能整除的真实列数。
using System.Data;
using WowDBEditor.Core;

namespace WowDBEditor.SmokeTest;

internal static class FieldCountDriftTest
{
    public static int Run(DefinitionService definitions, string samplePath)
    {
        Console.WriteLine("=== 字段数写错的表能否打开 ===");
        if (!File.Exists(samplePath))
        {
            Console.WriteLine($"  跳过（样本不存在）: {samplePath}");
            return 0;
        }

        var headerFields = BitConverter.ToInt32(File.ReadAllBytes(samplePath), 8);
        var headerRecord = BitConverter.ToInt32(File.ReadAllBytes(samplePath), 12);
        Console.WriteLine($"  文件头：{headerFields} 列 / 每条 {headerRecord} 字节" +
                          $"（{headerRecord} ÷ {headerFields} 余 {headerRecord % headerFields}）");

        using var table = DbTable.Open(samplePath, definitions, null);
        Console.WriteLine($"  打开成功：{table.RowCount} 行 / {table.Columns.Count} 列 / 每条 {table.RecordSize} 字节");

        if (table.RecordSize % table.Columns.Count != 0)
            throw new Exception($"列数仍除不尽：{table.RecordSize} / {table.Columns.Count}");

        var width = table.RecordSize / table.Columns.Count;
        if (width is not (1 or 2 or 4 or 8))
            throw new Exception($"列宽非法：{width}");

        if (table.Columns[0].Key != "ID")
            throw new Exception($"首列不是 ID：{table.Columns[0].Key}");
        Console.WriteLine($"  首列 = {table.Columns[0].Key} / 末列 = {table.Columns[^1].Key} / 每列 {width} 字节");

        var data = table.CreateDataTable();
        if (data.Rows.Count != table.RowCount)
            throw new Exception($"行数不符：{data.Rows.Count} vs {table.RowCount}");

        // 保存到临时文件：必须能重新打开，且头部字段数已被修正为可整除的值
        var outPath = Path.Combine(Path.GetTempPath(), "wdbc_drift_" + Guid.NewGuid().ToString("N")[..8] + ".dbc");
        try
        {
            table.Save(data, outPath);
            var savedFields = BitConverter.ToInt32(File.ReadAllBytes(outPath), 8);
            var savedRecord = BitConverter.ToInt32(File.ReadAllBytes(outPath), 12);
            Console.WriteLine($"  保存后头部：{savedFields} 列 / 每条 {savedRecord} 字节");
            if (savedRecord % savedFields != 0)
                throw new Exception($"保存后仍除不尽：{savedRecord} / {savedFields}");

            using var reopened = DbTable.Open(outPath, definitions, null);
            if (reopened.RowCount != table.RowCount)
                throw new Exception("保存后行数变了");
            Console.WriteLine($"  保存后可重开：{reopened.RowCount} 行 / {reopened.Columns.Count} 列");
        }
        finally
        {
            try { File.Delete(outPath); } catch { /* 临时文件删不掉不影响结论 */ }
        }

        Console.WriteLine("  ✓ 通过");
        return 0;
    }
}
