using System.Buffers.Binary;
using WowDBEditor.Core;

namespace WowDBEditor.SmokeTest;

/// <summary>
/// DBC 格式修复（WdbcFormatRepair）的自动化验证：拿真实 WDBC 复制若干份，分别把头里的
/// 字段数 / 记录条数 / 记录长度 / 字符串块大小改错、在尾部追加全零填充，确认：
///   正常文件不误报；坏文件被正确诊断；修复后与原始文件逐字节一致；备份保留修复前内容；
///   截断 / 尾部非零垃圾 / 多出来的列全是 0 / 混合列宽表 这些情况不误修。
/// </summary>
internal static class HeaderRepairTest
{
    public static void Run(string sourcePath, string workDir)
    {
        if (!File.Exists(sourcePath))
        {
            Console.WriteLine("SKIP: 样本文件不存在 " + sourcePath);
            return;
        }

        var original = File.ReadAllBytes(sourcePath);
        var rows = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(4));
        var fields = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(8));
        var recordSize = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(12));
        var stringSize = BinaryPrimitives.ReadInt32LittleEndian(original.AsSpan(16));
        Require(rows > 100 && fields > 2 && recordSize == fields * 4, "样本得是 4 字节定长、带若干行的 WDBC");

        // 1) 正常文件必须判定为“无需修复”，不能误报、也不能被修
        var healthy = WdbcFormatRepair.Inspect(sourcePath);
        Require(healthy.Status == WdbcFormatStatus.Healthy && !healthy.CanFix && healthy.Reason == "表头一致，无需修复",
            $"正常文件被误判: {healthy.StatusText} / {healthy.Reason}");
        var noop = WdbcFormatRepair.Repair(sourcePath, backup: false);
        Require(!noop.Changed && noop.BackupPath == null, "正常文件被 Repair 改动了");
        Console.WriteLine("  正常文件不误报 OK");

        // 2) 字段数写少 1 列：识别 → 修复 → 逐字节回原 → 备份正确 → 读取器确认
        {
            var path = Copy(workDir, "fields", sourcePath);
            PatchHeader(path, fields: fields - 1);
            var report = WdbcFormatRepair.Inspect(path);
            Require(report.CanFix && report.Kind == WdbcRepairKind.Fields && report.NewFields == fields &&
                    report.Rows == rows && report.DeclaredFieldsOk(fields - 1),
                $"字段数写少没被识别: {report.StatusText} {report.Reason}");
            Require(report.Checks.Count >= 2, "字段数诊断缺少校验依据");
            var damaged = File.ReadAllBytes(path);
            var outcome = WdbcFormatRepair.Repair(path, backup: true);
            Require(outcome.Changed && outcome.Summaries.Count == 1, "字段数修复没生效");
            Require(outcome.BackupPath != null && File.Exists(outcome.BackupPath), "没有生成备份");
            Require(File.ReadAllBytes(outcome.BackupPath).AsSpan().SequenceEqual(damaged), "备份不是修复前内容");
            var repaired = File.ReadAllBytes(path);
            Require(repaired.AsSpan().SequenceEqual(original), "字段数修复后与原始文件不一致");
            Require(OnlyHeaderDiff(damaged, repaired), "修复动了头部以外的字节");
            Require(WdbcFormatRepair.Inspect(path).Status == WdbcFormatStatus.Healthy, "修复后仍不是正常");

            var service = new DefinitionService(DefinitionService.FindDefinitionsDirectory(AppContext.BaseDirectory)
                                                ?? @"G:\WoWTools\DBReader\WoWDBDefs\definitions");
            using (var table = DbTable.Open(path, service))
            {
                Require(table.Columns.Count == fields, $"修好后打开列数 {table.Columns.Count} 与头部 {fields} 不一致");
                Require(!table.HeaderFieldsCorrected, "修好后打开不应再触发字段数纠正");
            }

            // 写前复核：检测后头又被改过 → 拒写
            File.WriteAllBytes(path, damaged);
            var staleReport = WdbcFormatRepair.Inspect(path);
            PatchHeader(path, fields: fields - 2);
            var threw = false;
            try { WdbcFormatRepair.Fix(staleReport, backup: false); }
            catch (InvalidOperationException) { threw = true; }
            Require(threw, "文件头被改动后 Fix 仍然写了");

            File.Delete(outcome.BackupPath);
            File.Delete(path);
            Console.WriteLine($"  字段数写错 OK（{fields - 1} → {fields}，只改头部 4 字节，备份保留原内容，修后逐字节回原）");
        }

        // 3) 其余各种“数据完好、头写坏 / 尾部多填充”的情况
        ExpectRepair(sourcePath, workDir, "rows_minus", p => PatchHeader(p, rows: rows - 1),
            WdbcRepairKind.Rows, r => r.NewRows == rows, $"记录条数 {rows - 1:N0} → {rows:N0}");
        ExpectRepair(sourcePath, workDir, "rows_plus", p => PatchHeader(p, rows: rows + 1),
            WdbcRepairKind.Rows, r => r.NewRows == rows, $"记录条数 {rows + 1:N0} → {rows:N0}");
        ExpectRepair(sourcePath, workDir, "rows_zero", p => PatchHeader(p, rows: 0),
            WdbcRepairKind.Rows, r => r.NewRows == rows, $"记录条数 0 → {rows:N0}");
        ExpectRepair(sourcePath, workDir, "size_plus", p => PatchHeader(p, recordSize: recordSize + 4),
            WdbcRepairKind.RecordSize, r => r.NewRecordSize == recordSize, $"记录长度 {recordSize + 4} → {recordSize}");
        ExpectRepair(sourcePath, workDir, "size_minus", p => PatchHeader(p, recordSize: recordSize - 4),
            WdbcRepairKind.RecordSize, r => r.NewRecordSize == recordSize && r.NewFields == fields,
            $"记录长度 {recordSize - 4} → {recordSize}");
        ExpectRepair(sourcePath, workDir, "pad", p => AppendZeros(p, 16),
            WdbcRepairKind.TrailingPadding, r => r.TrimBytes == 16 && r.NewRows == rows && r.NewFields == fields,
            "截掉尾部 16 字节全零填充");

        if (stringSize > 0)
        {
            ExpectRepair(sourcePath, workDir, "str_zero", p => PatchHeader(p, stringSize: 0),
                WdbcRepairKind.StringSize, r => r.NewStringSize == stringSize, $"字符串块大小 0 → {stringSize:N0}");
            ExpectRepair(sourcePath, workDir, "str_half", p => PatchHeader(p, stringSize: stringSize / 2),
                WdbcRepairKind.StringSize, r => r.NewStringSize == stringSize,
                $"字符串块大小 {stringSize / 2:N0} → {stringSize:N0}");
        }
        else
        {
            Console.WriteLine("  SKIP: 样本没有字符串块，跳过字符串块大小诊断");
        }

        // 4) 两处同时坏：先修行数，再修字段数（连续修复链）
        {
            var path = Copy(workDir, "chain", sourcePath);
            PatchHeader(path, rows: rows - 1, fields: fields - 1);
            var report = WdbcFormatRepair.Inspect(path);
            Require(report.CanFix && report.Kind == WdbcRepairKind.Rows, $"连环损坏第一处没认出行数: {report.StatusText} {report.Reason}");
            var outcome = WdbcFormatRepair.Repair(path, backup: true);
            Require(outcome.Changed && outcome.Summaries.Count == 2, $"连环修复应分两步，实际 {outcome.Summaries.Count} 步");
            Require(outcome.After.Status == WdbcFormatStatus.Healthy, "连环修复后仍不正常：" + outcome.After.Reason);
            Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(original), "连环修复后与原始文件不一致");
            if (outcome.BackupPath != null) File.Delete(outcome.BackupPath);
            File.Delete(path);
            Console.WriteLine($"  连环修复（行数 + 字段数）OK：{outcome.SummaryText}");
        }

        // 5) 反例：截断的文件只报告不修
        {
            var path = Copy(workDir, "truncated", sourcePath);
            var length = original.Length;
            var cut = 0;
            for (var k = 1; k <= 64 && cut == 0; k++)
                if (original[length - 1 - k] != 0) cut = k;
            if (cut == 0)
            {
                Console.WriteLine("  SKIP: 找不到非零字节做截断样本");
                File.Delete(path);
            }
            else
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.None))
                    fs.SetLength(length - cut);
                var report = WdbcFormatRepair.Inspect(path);
                Require(!report.CanFix && report.Status == WdbcFormatStatus.Unrepairable,
                    $"截断 {cut} 字节的文件不该被判为可修: {report.StatusText} {report.Summary} {report.Reason}");
                var outcome = WdbcFormatRepair.Repair(path, backup: false);
                Require(!outcome.Changed && new FileInfo(path).Length == length - cut, "不可修的文件被动了");
                File.Delete(path);
                Console.WriteLine($"  截断 {cut} 字节 → 只报告不修 OK（{report.Reason}）");
            }
        }

        // 6) 反例：尾部是 0xAB 垃圾
        {
            var path = Copy(workDir, "garbage", sourcePath);
            AppendBytes(path, Enumerable.Repeat((byte)0xAB, 10).ToArray());
            var report = WdbcFormatRepair.Inspect(path);
            Require(!report.CanFix && report.Status == WdbcFormatStatus.Unrepairable,
                $"尾部非零垃圾不该被判为可修: {report.StatusText} {report.Summary} {report.Reason}");
            File.Delete(path);
            Console.WriteLine($"  尾部非零垃圾 → 只报告不修 OK（{report.Reason}）");
        }

        // 7) 反例：头写少了 1 列，但多出来的那列全是 0（可能是 int64 的高位）→ 不修
        {
            var path = Copy(workDir, "zerocol", sourcePath);
            ZeroColumn(path, rows, recordSize, fields - 1);
            PatchHeader(path, fields: fields - 1);
            var report = WdbcFormatRepair.Inspect(path);
            Require(!report.CanFix && report.Status == WdbcFormatStatus.Unrepairable && report.Reason.Contains("全是 0"),
                $"全是 0 的“多出来一列”不该被判为可修: {report.StatusText} {report.Summary} {report.Reason}");
            File.Delete(path);
            Console.WriteLine($"  多出来的列全是 0 → 不修 OK（{report.Reason}）");
        }

        // 8) 反例：不是 WDBC
        {
            var path = Path.Combine(workDir, "repair_notwdbc.dbc");
            File.WriteAllText(path, "this is not a dbc file");
            var report = WdbcFormatRepair.Inspect(path);
            Require(report.Status == WdbcFormatStatus.NotWdbc && !report.CanFix, "非 WDBC 文件判定不对: " + report.StatusText);
            File.Delete(path);
            Console.WriteLine("  非 WDBC → 跳过 OK");
        }

        // 9) 混合列宽表不能误判（顺手拿样本同目录里的真实表验证）
        var dir = Path.GetDirectoryName(sourcePath);
        foreach (var name in new[] { "SpellItemEnchantmentCondition.dbc", "CharBaseInfo.dbc", "CharacterAdvancement.dbc" })
        {
            var mixed = Path.Combine(dir ?? "", name);
            if (!File.Exists(mixed)) continue;
            var report = WdbcFormatRepair.Inspect(mixed);
            Require(report.Status == WdbcFormatStatus.Healthy && !report.CanFix, $"混合列宽表 {name} 被误判: {report.StatusText} {report.Reason}");
            Console.WriteLine($"  混合列宽表 {name} 不误报 OK（{report.Reason}）");
        }
    }

    /// <summary>损坏 → 诊断 → 修复 → 逐字节回原 的标准流程。</summary>
    private static void ExpectRepair(string sourcePath, string workDir, string label, Action<string> damage,
        WdbcRepairKind kind, Func<WdbcFormatReport, bool> verify, string summaryContains)
    {
        var path = Copy(workDir, label, sourcePath);
        damage(path);
        var report = WdbcFormatRepair.Inspect(path);
        Require(report.CanFix && report.Kind == kind, $"{label}：没被识别为 {kind}（状态 {report.StatusText}：{report.Reason}）");
        Require(verify(report), $"{label}：诊断值不对（{report.Summary}）");
        Require(report.Summary != null && report.Summary.Contains(summaryContains),
            $"{label}：修复摘要不含“{summaryContains}”：{report.Summary}");

        var damaged = File.ReadAllBytes(path);
        var outcome = WdbcFormatRepair.Repair(path, backup: true);
        Require(outcome.Changed, $"{label}：Repair 没改动");
        Require(outcome.BackupPath != null && File.Exists(outcome.BackupPath) &&
                File.ReadAllBytes(outcome.BackupPath).AsSpan().SequenceEqual(damaged), $"{label}：备份不是修复前内容");
        Require(File.ReadAllBytes(path).AsSpan().SequenceEqual(File.ReadAllBytes(sourcePath)), $"{label}：修复后与原始文件不一致");
        var after = WdbcFormatRepair.Inspect(path);
        Require(after.Status == WdbcFormatStatus.Healthy, $"{label}：修复后状态不是正常（{after.StatusText}：{after.Reason}）");

        File.Delete(outcome.BackupPath);
        File.Delete(path);
        Console.WriteLine($"  {label} OK：{outcome.SummaryText}");
    }

    private static string Copy(string workDir, string label, string sourcePath)
    {
        var name = "repair_" + label + "_" + Path.GetFileName(sourcePath);
        var path = Path.Combine(workDir, name);
        File.Delete(path + ".bak");
        File.Copy(sourcePath, path, overwrite: true);
        return path;
    }

    /// <summary>相对“坏文件”的差异必须全部落在头部 20 个字节里（且 8 字节计数区确实变了）。</summary>
    private static bool OnlyHeaderDiff(byte[] before, byte[] after)
    {
        if (before.Length != after.Length) return false;
        var diffs = 0;
        for (var i = 0; i < before.Length; i++)
        {
            if (before[i] == after[i]) continue;
            diffs++;
            if (i >= WdbcFormatRepair.HeaderSize) return false;
        }
        return diffs is >= 1 and <= 4;
    }

    private static void PatchHeader(string path, int? rows = null, int? fields = null, int? recordSize = null,
        int? stringSize = null)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var buffer = new byte[4];
        void Write(int offset, int value)
        {
            BinaryPrimitives.WriteInt32LittleEndian(buffer, value);
            stream.Position = offset;
            stream.Write(buffer, 0, 4);
        }
        if (rows != null) Write(4, rows.Value);
        if (fields != null) Write(8, fields.Value);
        if (recordSize != null) Write(12, recordSize.Value);
        if (stringSize != null) Write(16, stringSize.Value);
        stream.Flush(true);
    }

    private static void AppendZeros(string path, int count) => AppendBytes(path, new byte[count]);

    private static void AppendBytes(string path, byte[] bytes)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.None);
        stream.Write(bytes, 0, bytes.Length);
        stream.Flush(true);
    }

    /// <summary>把每行最后一个字段（4 字节）清零，模拟“多出来的列全是 0”。</summary>
    private static void ZeroColumn(string path, int rows, int recordSize, int column)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var zero = new byte[4];
        for (var r = 0; r < rows; r++)
        {
            stream.Position = WdbcFormatRepair.HeaderSize + (long)r * recordSize + (long)column * 4;
            stream.Write(zero, 0, 4);
        }
        stream.Flush(true);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}

internal static class WdbcFormatReportTestExtensions
{
    public static bool DeclaredFieldsOk(this WdbcFormatReport report, int expected) => report.Fields == expected;
}