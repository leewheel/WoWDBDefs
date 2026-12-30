using System.Buffers.Binary;
using System.Text;

namespace WowDBEditor.Core;

public enum WdbcFormatStatus
{
    /// <summary>不是 WDBC（文件太小、WDB2/WDC 等新格式）。</summary>
    NotWdbc,
    /// <summary>表头数学上自洽，无需修复。</summary>
    Healthy,
    /// <summary>数据区完整，只靠改文件头（必要时截掉尾部全零填充）就能恢复。</summary>
    Repairable,
    /// <summary>确实对不上，但无法自动判定原结构（截断、尾部非零垃圾、两种解释都成立等）。</summary>
    Unrepairable,
}

public enum WdbcRepairKind
{
    None,
    /// <summary>头部字段数写错（典型：少写列，如 76 → 77）。</summary>
    Fields,
    /// <summary>头部记录条数写错。</summary>
    Rows,
    /// <summary>头部每条记录长度写错。</summary>
    RecordSize,
    /// <summary>头部字符串块大小写错。</summary>
    StringSize,
    /// <summary>文件尾部有多余的全零填充。</summary>
    TrailingPadding,
}

/// <summary>对一个 WDBC 文件“格式是否损坏、怎么修”的诊断报告。</summary>
public sealed class WdbcFormatReport
{
    public string Path { get; init; }
    public string FileName => System.IO.Path.GetFileName(Path ?? "");
    /// <summary>文件魔数（前 4 个字符）；读不到时为 null。</summary>
    public string Format { get; init; }
    public long FileLength { get; init; }
    public WdbcFormatStatus Status { get; init; }
    public WdbcRepairKind Kind { get; init; }
    /// <summary>结论 / 不能修的原因（一句话）。</summary>
    public string Reason { get; init; }

    // 文件头里声明的值（非 WDBC 时全为 0）
    public int Rows { get; init; }
    public int Fields { get; init; }
    public int RecordSize { get; init; }
    public int StringSize { get; init; }

    // 修复后的目标值；不可修复时与声明值相同
    public int NewRows { get; init; }
    public int NewFields { get; init; }
    public int NewRecordSize { get; init; }
    public int NewStringSize { get; init; }
    /// <summary>修复时要截掉的尾部字节数（只有全零填充才会 > 0）。</summary>
    public long TrimBytes { get; init; }

    /// <summary>修复方案摘要，例如“字段数 76 → 77（记录 308 字节 ÷ 4）”。</summary>
    public string Summary { get; init; }
    /// <summary>支撑这次判断的校验依据，给界面/工具结果展示用。</summary>
    public IReadOnlyList<string> Checks { get; init; } = Array.Empty<string>();

    public bool CanFix => Status == WdbcFormatStatus.Repairable;

    /// <summary>可修复时，改动的是哪一项（中文标签）。</summary>
    public string ChangeLabel => Kind switch
    {
        WdbcRepairKind.Fields => "字段数",
        WdbcRepairKind.Rows => "记录条数",
        WdbcRepairKind.RecordSize => "记录长度",
        WdbcRepairKind.StringSize => "字符串块大小",
        WdbcRepairKind.TrailingPadding => "尾部填充",
        _ => ""
    };

    public string IssueText => Kind switch
    {
        WdbcRepairKind.Fields => "头部字段数写错",
        WdbcRepairKind.Rows => "头部记录条数写错",
        WdbcRepairKind.RecordSize => "头部记录长度写错",
        WdbcRepairKind.StringSize => "头部字符串块大小写错",
        WdbcRepairKind.TrailingPadding => "文件尾部有多余填充",
        _ => ""
    };

    public string StatusText => Status switch
    {
        WdbcFormatStatus.Repairable => "可修复",
        WdbcFormatStatus.Healthy => "正常",
        WdbcFormatStatus.Unrepairable => "无法自动修复",
        _ => "跳过"
    };

    /// <summary>列表里“问题”列：可修复显示类别，否则显示状态。</summary>
    public string ProblemText => CanFix ? IssueText : StatusText;

    /// <summary>列表里“修复方案”列。</summary>
    public string SolveText => CanFix ? Summary : Reason;

    public override string ToString() => $"{FileName}：{(CanFix ? Summary : Reason)}";
}

/// <summary>一次 Repair 调用的结果（可能连续修了多处）。</summary>
public sealed class WdbcRepairOutcome
{
    public string Path { get; init; }
    public bool Changed { get; init; }
    public string BackupPath { get; init; }
    public IReadOnlyList<string> Summaries { get; init; } = Array.Empty<string>();
    public WdbcFormatReport Before { get; init; }
    public WdbcFormatReport After { get; init; }
    public string SummaryText => string.Join("；", Summaries);
}

/// <summary>
/// WDBC 文件“格式损坏”的诊断与修复。
///
/// 前提是数据区本身是好的（记录 + 字符串块），坏的只是文件头里的计数或尾部多了填充：
///   · 头部字段数写错（COA 导出管线会把某些表写成 N-1，例如头写 76 列、记录 308 字节 = 77×4）
///   · 头部记录条数写错（写少/写多/写成 0）
///   · 头部记录长度写错（与字段数对不上，但文件长度能整除验证）
///   · 头部字符串块大小写错（写少/写多/写成 0）
///   · 文件尾部多了全零填充（保存管线按簇对齐写入之类）
/// 修复只动文件头那 20 个字节（必要时截掉尾部全零填充），记录区和字符串块一个字节都不碰，
/// 而且写之前必定先备份为 .bak。
///
/// 不猜的情况：混合列宽表（列数多于 4 字节槽位，如 CharacterAdvancement）、多出来的列全是 0
/// （可能是 int64 的高位）、文件被截断、尾部是非零垃圾、多种解释都自洽——这些都只报告不动手。
/// </summary>
public static class WdbcFormatRepair
{
    public const string Magic = "WDBC";
    public const int HeaderSize = 20;
    /// <summary>头部字段数与 4 字节列数之间允许的最大偏差（和 WdbcTable 的探测范围一致）。</summary>
    public const int MaxFieldDrift = 8;
    private const int SampleRows = 2000;
    private const int MaxRepairRounds = 4;

    // ───────────────────────────── 诊断 ─────────────────────────────

    /// <summary>读一个文件的头并判断格式是否损坏。任何异常都收敛成“无法修复 + 原因”，不抛出。</summary>
    public static WdbcFormatReport Inspect(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            var length = stream.Length;
            if (length < HeaderSize)
                return Simple(path, WdbcFormatStatus.NotWdbc, "文件小于 20 字节", null, length);

            var header = new byte[HeaderSize];
            var read = 0;
            while (read < HeaderSize)
            {
                var n = stream.Read(header, read, HeaderSize - read);
                if (n <= 0) break;
                read += n;
            }
            if (read < HeaderSize)
                return Simple(path, WdbcFormatStatus.NotWdbc, "文件头读不全", null, length);

            var format = Encoding.ASCII.GetString(header, 0, 4);
            if (format != Magic)
                return Simple(path, WdbcFormatStatus.NotWdbc, "不是 WDBC（WDB2/WDC 等新格式暂不支持格式修复）", format, length);

            var rows = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
            var fields = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
            var recordSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
            var stringSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));

            if (rows < 0 || fields <= 0 || recordSize <= 0 || stringSize < 0)
            {
                return new WdbcFormatReport
                {
                    Path = path, Format = format, FileLength = length,
                    Status = WdbcFormatStatus.Unrepairable, Kind = WdbcRepairKind.None,
                    Reason = $"头部数值异常（{rows} 行 / {fields} 字段 / 记录 {recordSize} 字节 / 字符串块 {stringSize} 字节），无法推断原结构",
                    Rows = Math.Max(rows, 0), Fields = Math.Max(fields, 0), RecordSize = Math.Max(recordSize, 0), StringSize = Math.Max(stringSize, 0),
                    NewRows = Math.Max(rows, 0), NewFields = Math.Max(fields, 0), NewRecordSize = Math.Max(recordSize, 0), NewStringSize = Math.Max(stringSize, 0),
                };
            }

            return InspectWdbc(stream, path, format, length, rows, fields, recordSize, stringSize);
        }
        catch (Exception ex)
        {
            return Simple(path, WdbcFormatStatus.Unrepairable, "读取失败：" + ex.Message, null, 0);
        }
    }

    private static WdbcFormatReport InspectWdbc(FileStream stream, string path, string format, long length,
        int rows, int fields, int recordSize, int stringSize)
    {
        var payload = length - HeaderSize;
        var declaredTotal = (long)HeaderSize + (long)rows * recordSize + stringSize;
        var checks = new List<string>();

        WdbcFormatReport Make(WdbcFormatStatus status, WdbcRepairKind kind, string reason,
            int newRows = -1, int newFields = -1, int newRecordSize = -1, int newStringSize = -1,
            long trimBytes = 0, string summary = null, IEnumerable<string> extraChecks = null)
        {
            var allChecks = new List<string>(checks);
            if (extraChecks != null) allChecks.AddRange(extraChecks);
            return new WdbcFormatReport
            {
                Path = path, Format = format, FileLength = length, Status = status, Kind = kind, Reason = reason,
                Rows = rows, Fields = fields, RecordSize = recordSize, StringSize = stringSize,
                NewRows = newRows >= 0 ? newRows : rows,
                NewFields = newFields >= 0 ? newFields : fields,
                NewRecordSize = newRecordSize >= 0 ? newRecordSize : recordSize,
                NewStringSize = newStringSize >= 0 ? newStringSize : stringSize,
                TrimBytes = trimBytes, Summary = summary, Checks = allChecks,
            };
        }

        // ── 情况 0：声明的总长度与文件长度完全吻合 ──
        if (declaredTotal == length)
        {
            if (recordSize % 4 == 0)
            {
                var four = recordSize / 4;
                if (fields == four)
                    return Make(WdbcFormatStatus.Healthy, WdbcRepairKind.None, "表头一致，无需修复");

                if (fields > four)
                    // 列数多于 4 字节槽位：混合列宽表（CharacterAdvancement、SpellItemEnchantmentCondition 之类），
                    // 文件长度自洽，不动它。
                    return Make(WdbcFormatStatus.Healthy, WdbcRepairKind.None,
                        $"表头自洽（{fields} 列 / 记录 {recordSize} 字节，属混合列宽表），无需修复");

                // fields < four：4 字节定长表，头里的字段数写少了
                var missing = four - fields;
                if (missing > MaxFieldDrift)
                    return Make(WdbcFormatStatus.Unrepairable, WdbcRepairKind.None,
                        $"按 4 字节算是 {four} 列，比头里的 {fields} 列多 {missing} 列，超出可信范围（最多 {MaxFieldDrift} 列），不敢自动修");

                var sampled = ExtraColumnsHaveData(stream, rows, recordSize, fields, four);
                if (sampled <= 0)
                    return Make(WdbcFormatStatus.Unrepairable, WdbcRepairKind.None,
                        "多出来的列全是 0（可能是 int64 的高位），无法确定是否漏写列，不动它");

                checks.Add($"记录区 {rows:N0} 行 × {recordSize} 字节 + 字符串块 {stringSize:N0} 字节 + 头 20 字节 = 文件长度 {length:N0}（吻合）");
                checks.Add($"多出来的 {missing} 列在抽样 {sampled} 行里有非零数据");
                return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.Fields, "可修复",
                    newFields: four,
                    summary: $"字段数 {fields} → {four}（记录 {recordSize} 字节 ÷ 4）");
            }

            // recordSize 不是 4 的倍数：混合列宽表，只要长度自洽就不动
            return Make(WdbcFormatStatus.Healthy, WdbcRepairKind.None,
                $"表头一致（混合列宽：{fields} 列 / 记录 {recordSize} 字节），无需修复");
        }

        var diff = length - declaredTotal; // > 0：文件比头部声明的多；< 0：比头部声明的短

        // ── 情况 1：文件更长 ──
        if (diff > 0)
        {
            // 1a. 尾部全是 0 → 多余的填充，截掉
            if (AllZero(stream, length - diff, diff))
            {
                checks.Add($"尾部 {diff:N0} 字节全为 0x00");
                checks.Add($"截掉后长度 {declaredTotal:N0} = 头 20 + {rows:N0} 行 × {recordSize} 字节 + 字符串块 {stringSize:N0}");
                return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.TrailingPadding, "可修复",
                    trimBytes: diff,
                    summary: $"截掉尾部 {diff:N0} 字节全零填充（文件 {length:N0} → {declaredTotal:N0} 字节）");
            }

            // 1b. 字符串块大小写小了：文件长度 - 头 - 记录区 = 真实字符串块大小
            var stringNew = payload - (long)rows * recordSize;
            var stringOk = stringNew > 0 && stringNew <= int.MaxValue &&
                           StringBlockLooksValid(stream, HeaderSize + (long)rows * recordSize, stringNew);

            // 1c. 记录条数写少了：多出来的正好是整数行记录，有非零数据，而且字符串块挪到新位置后依然正常
            long rowsNew = 0;
            var rowsOk = false;
            long addedRows = 0;
            if (diff % recordSize == 0)
            {
                addedRows = diff / recordSize;
                rowsNew = rows + addedRows;
                rowsOk = rowsNew <= int.MaxValue && AddedRowsLookReal(stream, HeaderSize + (long)rows * recordSize, recordSize, (int)addedRows);
                if (rowsOk && stringSize > 0)
                    rowsOk = StringBlockLooksValid(stream, HeaderSize + rowsNew * recordSize, stringSize);
            }

            // 1d. 记录长度写小了：(文件长度 − 头 − 字符串块) ÷ 行数 = 真实记录长度
            long sizeUp = 0;
            var sizeUpOk = false;
            if (payload >= stringSize && rows > 0 && (payload - stringSize) % rows == 0)
            {
                sizeUp = (payload - stringSize) / rows;
                sizeUpOk = sizeUp > recordSize && sizeUp <= int.MaxValue && sizeUp % 4 == 0 && fields <= sizeUp / 4;
            }

            // 可能不止一种解释都自洽（多出来的正好是一行记录，同时也像字符串块少记了这么多字节）。
            // 按可信度优先：多出来的正好是整数行真记录 > 记录长度写小 > 字符串块写小。
            if (rowsOk)
            {
                checks.Add($"多出来的 {addedRows:N0} 行（偏移 {HeaderSize + (long)rows * recordSize:N0} 起）有非零数据" +
                           (stringSize > 0 ? "，字符串块挪到新位置后仍是完整的文本块" : ""));
                checks.Add($"长度 {length:N0} = 头 20 + {rowsNew:N0} 行 × {recordSize} 字节 + 字符串块 {stringSize:N0}");
                return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.Rows, "可修复",
                    newRows: (int)rowsNew,
                    summary: $"记录条数 {rows:N0} → {rowsNew:N0}（多出来的 {addedRows:N0} 行 × {recordSize} 字节 = {diff:N0} 字节）");
            }

            if (sizeUpOk)
            {
                checks.Add($"长度 {length:N0} = 头 20 + {rows:N0} 行 × {sizeUp} 字节 + 字符串块 {stringSize:N0}");
                checks.Add($"新记录长度 {sizeUp} ÷ 4 = {sizeUp / 4} 列，头里字段数 {fields} 不超过它");
                return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.RecordSize, "可修复",
                    newRecordSize: (int)sizeUp,
                    summary: $"记录长度 {recordSize} → {sizeUp}（(文件长度 − 头 20 − 字符串块 {stringSize:N0}) ÷ {rows:N0} 行）");
            }

            if (stringOk)
            {
                checks.Add($"新字符串块 {stringNew:N0} 字节位于偏移 {HeaderSize + (long)rows * recordSize:N0}，末尾 0x00、文本字符占比正常（像完整的字符串块）");
                checks.Add($"长度 {length:N0} = 头 20 + {rows:N0} 行 × {recordSize} 字节 + 字符串块 {stringNew:N0}");
                return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.StringSize, "可修复",
                    newStringSize: (int)stringNew,
                    summary: $"字符串块大小 {stringSize:N0} → {stringNew:N0}（文件长度 − 头 20 − 记录区 {rows:N0}×{recordSize}）");
            }

            return Make(WdbcFormatStatus.Unrepairable, WdbcRepairKind.None,
                $"文件比头部声明的多 {diff:N0} 字节非零数据，对不上任何一种结构（不是整数行记录 / 记录长度除不尽 / 字符串块末尾不是 NUL）");
        }

        // ── 情况 2：文件更短（diff < 0） ──
        var shortBy = -diff;

        // 2a. 字符串块大小写大了：文件长度 - 头 - 记录区 = 真实字符串块大小（≥ 0）
        var stringLess = payload - (long)rows * recordSize;
        var stringLessOk = stringLess >= 0 && stringLess <= int.MaxValue &&
                           (stringLess == 0 || StringBlockLooksValid(stream, HeaderSize + (long)rows * recordSize, stringLess));

        // 2b. 记录条数写多了
        long rowsLess = 0;
        var rowsLessOk = false;
        if (payload >= stringSize && (payload - stringSize) % recordSize == 0)
        {
            rowsLess = (payload - stringSize) / recordSize;
            rowsLessOk = rowsLess < rows;
        }

        // 2c. 记录长度写大了：文件长度 - 头 - 字符串块 = 真实记录区，能整除行数，且是合法的 4 字节列布局
        long sizeLess = 0;
        var sizeLessOk = false;
        if (payload >= stringSize && rows > 0 && (payload - stringSize) % rows == 0)
        {
            sizeLess = (payload - stringSize) / rows;
            sizeLessOk = sizeLess > 0 && sizeLess < recordSize && sizeLess % 4 == 0 && fields <= sizeLess / 4;
        }

        // 文件短了一截时，同样可能出现多种都自洽的解释（比如“多算了一行”和“字符串块多算了 S 字节”
// 是同一个文件长度的两种说法）。按可信度优先：多算了一行记录 > 记录长度写大 > 字符串块写大。
        if (rowsLessOk)
        {
            checks.Add($"文件长度 {length:N0} = 头 20 + {rowsLess:N0} 行 × {recordSize} 字节 + 字符串块 {stringSize:N0}");
            return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.Rows, "可修复",
                newRows: (int)rowsLess,
                summary: $"记录条数 {rows:N0} → {rowsLess:N0}（文件里实际只有 {rowsLess:N0} 行 × {recordSize} 字节）");
        }

        if (sizeLessOk)
        {
            checks.Add($"文件长度 {length:N0} = 头 20 + {rows:N0} 行 × {sizeLess} 字节 + 字符串块 {stringSize:N0}");
            checks.Add($"新记录长度 {sizeLess} ÷ 4 = {sizeLess / 4} 列，头里字段数 {fields} 不超过它");
            return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.RecordSize, "可修复",
                newRecordSize: (int)sizeLess,
                summary: $"记录长度 {recordSize} → {sizeLess}（(文件长度 − 头 20 − 字符串块 {stringSize:N0}) ÷ {rows:N0} 行）");
        }

        if (stringLessOk)
        {
            checks.Add(stringLess == 0
                ? "文件长度 = 头 20 + 记录区（没有字符串块），字符串块大小应改为 0"
                : $"新字符串块 {stringLess:N0} 字节位于偏移 {HeaderSize + (long)rows * recordSize:N0}，末尾 0x00、文本字符占比正常（像完整的字符串块）");
            return Make(WdbcFormatStatus.Repairable, WdbcRepairKind.StringSize, "可修复",
                newStringSize: (int)stringLess,
                summary: $"字符串块大小 {stringSize:N0} → {stringLess:N0}（文件长度 − 头 20 − 记录区 {rows:N0}×{recordSize}）");
        }

        return Make(WdbcFormatStatus.Unrepairable, WdbcRepairKind.None,
            $"文件比头部声明的短 {shortBy:N0} 字节：数据区不完整（可能被截断），不能只靠格式修复");
    }

    private static WdbcFormatReport Simple(string path, WdbcFormatStatus status, string reason, string format, long length) =>
        new()
        {
            Path = path, Format = format, FileLength = length, Status = status, Kind = WdbcRepairKind.None,
            Reason = reason
        };

    // ───────────────────────────── 数据校验辅助 ─────────────────────────────

    private static bool ReadAt(FileStream stream, long offset, byte[] buffer, int count)
    {
        if (offset < 0 || offset + count > stream.Length)
            return false;
        stream.Position = offset;
        var read = 0;
        while (read < count)
        {
            var n = stream.Read(buffer, read, count - read);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    /// <summary>
    /// 头里声明的列数之后、按 4 字节切法多出来的那几列，在抽样行里只要有非零数据，
    /// 才认为是“真少写了列”。返回抽样的行数；全是 0 返回 0。
    /// </summary>
    private static int ExtraColumnsHaveData(FileStream stream, int rows, int recordSize, int declared, int actual)
    {
        if (rows <= 0 || actual <= declared)
            return 0;

        var extraBytes = (actual - declared) * 4;
        var buffer = new byte[extraBytes];
        var step = Math.Max(1, rows / SampleRows);
        var sampled = 0;
        for (long r = 0; r < rows; r += step)
        {
            sampled++;
            if (!ReadAt(stream, HeaderSize + r * recordSize + (long)declared * 4, buffer, extraBytes))
                return 0;
            for (var i = 0; i + 4 <= extraBytes; i += 4)
                if (BinaryPrimitives.ReadInt32LittleEndian(buffer.AsSpan(i)) != 0)
                    return sampled;
        }
        return 0;
    }

    /// <summary>
    /// 字符串块看起来是否正常：末尾是 0x00（最后一个串 NUL 结尾），且抽样里坏控制字符
    /// （0x01~0x08、0x0B、0x0C、0x0E~0x1F、0x7F）占比 ≤ 1%——真实字符串块几乎全是可打印文本 / UTF-8，
    /// 而把记录区错当成字符串块切出来的数据控制字符占比明显更高。
    /// 注意：真实 WDBC 的字符串块不一定以 0x00 开头（很多表没有空串槽位），所以不检查首字节。
    /// </summary>
    private static bool StringBlockLooksValid(FileStream stream, long start, long length)
    {
        if (length <= 0 || start < 0 || start + length > stream.Length)
            return false;
        var one = new byte[1];
        if (!ReadAt(stream, start + length - 1, one, 1) || one[0] != 0)
            return false;

        var sampleLength = (int)Math.Min(length, 64 * 1024);
        var buffer = new byte[sampleLength];
        if (!ReadAt(stream, start, buffer, sampleLength))
            return false;
        var bad = 0;
        foreach (var v in buffer)
        {
            if ((v >= 1 && v <= 8) || v == 11 || v == 12 || (v >= 14 && v <= 31) || v == 127)
                bad++;
        }
        return bad * 100 <= sampleLength;
    }

    private static bool AllZero(FileStream stream, long start, long length)
    {
        if (length <= 0) return true;
        var buffer = new byte[(int)Math.Min(length, 1 << 20)];
        stream.Position = start;
        var remaining = length;
        while (remaining > 0)
        {
            var want = (int)Math.Min(remaining, buffer.Length);
            var n = stream.Read(buffer, 0, want);
            if (n <= 0) return false;
            for (var i = 0; i < n; i++)
                if (buffer[i] != 0) return false;
            remaining -= n;
        }
        return true;
    }

    /// <summary>多出来的那几行记录看起来像真记录：抽样看每行头 4 字节（通常是 ID），有非零就算数。</summary>
    private static bool AddedRowsLookReal(FileStream stream, long start, int recordSize, int addedRows)
    {
        if (addedRows <= 0) return false;
        var step = Math.Max(1, addedRows / 16);
        var buffer = new byte[4];
        for (long r = 0; r < addedRows; r += step)
        {
            if (!ReadAt(stream, start + r * recordSize, buffer, 4))
                return false;
            if (BinaryPrimitives.ReadInt32LittleEndian(buffer) != 0)
                return true;
        }
        return false;
    }

    // ───────────────────────────── 扫描 ─────────────────────────────

    /// <summary>扫描目录下的 *.dbc / *.db2，返回每个文件的诊断结果（含正常的）。</summary>
    public static List<WdbcFormatReport> Scan(string directory, bool recursive = false, Action<int, int> progress = null)
    {
        var files = new List<string>();
        foreach (var pattern in new[] { "*.dbc", "*.db2" })
        {
            try
            {
                files.AddRange(Directory.GetFiles(directory, pattern,
                    recursive ? SearchOption.AllDirectories : SearchOption.TopDirectoryOnly));
            }
            catch
            {
                // 目录不可读就跳过
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        var reports = new List<WdbcFormatReport>(files.Count);
        for (var i = 0; i < files.Count; i++)
        {
            reports.Add(Inspect(files[i]));
            progress?.Invoke(i + 1, files.Count);
        }

        return reports;
    }

    // ───────────────────────────── 修复 ─────────────────────────────

    /// <summary>
    /// 按诊断结果修一次：改头部 20 字节（必要时截掉尾部全零填充）。
    /// 写前复核文件头没被别人改过；写后 flush 到磁盘。返回备份文件路径（没备份则为 null）。
    /// </summary>
    public static string Fix(WdbcFormatReport report, bool backup = true)
    {
        if (report == null || !report.CanFix)
            throw new InvalidOperationException("这个文件不可修复。");

        string backupPath = null;
        if (backup)
            backupPath = MakeBackup(report.Path);

        using var stream = new FileStream(report.Path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read);
        var header = new byte[HeaderSize];
        if (stream.Length < HeaderSize || !ReadAt(stream, 0, header, HeaderSize))
            throw new InvalidDataException("文件头读不全。");
        if (Encoding.ASCII.GetString(header, 0, 4) != Magic)
            throw new InvalidDataException("不是 WDBC 文件了。");

        var rows = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4));
        var fields = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(8));
        var recordSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(12));
        var stringSize = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(16));
        if (rows != report.Rows || fields != report.Fields || recordSize != report.RecordSize || stringSize != report.StringSize)
            throw new InvalidOperationException(
                $"文件头在检测后又被改过（现在是 {rows} 行 / {fields} 列 / 记录 {recordSize} 字节 / 字符串块 {stringSize} 字节），已跳过，请重新检测。");

        // 先校验目标长度，再动文件
        var expectedLength = (long)HeaderSize + (long)report.NewRows * report.NewRecordSize + report.NewStringSize;
        var targetLength = stream.Length - report.TrimBytes;
        if (targetLength != expectedLength)
            throw new InvalidOperationException(
                $"内部校验失败：目标长度 {targetLength} 与头部推算的 {expectedLength} 不一致，未写入。");

        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(4), report.NewRows);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(8), report.NewFields);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(12), report.NewRecordSize);
        BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(16), report.NewStringSize);

        stream.Position = 0;
        stream.Write(header, 0, HeaderSize);
        if (report.TrimBytes > 0)
            stream.SetLength(targetLength);

        stream.Flush(true);
        return backupPath;
    }

    /// <summary>
    /// 完整修复一个文件：检测 → 修复 → 再检测，直到正常或无法继续（最多 4 轮）。
    /// 整条链只生成一份备份（修复前原样）。不修改数据区，所以不需要“未保存修改”之类的确认。
    /// </summary>
    public static WdbcRepairOutcome Repair(string path, bool backup = true)
    {
        var before = Inspect(path);
        if (!before.CanFix)
        {
            return new WdbcRepairOutcome
            {
                Path = path, Changed = false, Before = before, After = before
            };
        }

        var backupPath = backup ? MakeBackup(path) : null;
        var summaries = new List<string>();
        var report = before;
        for (var round = 0; round < MaxRepairRounds && report.CanFix; round++)
        {
            Fix(report, backup: false);
            summaries.Add(report.Summary);
            report = Inspect(path);
        }

        return new WdbcRepairOutcome
        {
            Path = path,
            Changed = summaries.Count > 0,
            BackupPath = backupPath,
            Summaries = summaries,
            Before = before,
            After = report
        };
    }

    private static string MakeBackup(string path)
    {
        var candidate = path + ".bak";
        if (File.Exists(candidate))
            candidate = path + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss");
        var n = 1;
        while (File.Exists(candidate))
            candidate = path + ".bak-" + DateTime.Now.ToString("yyyyMMddHHmmss") + "-" + (n++);
        File.Copy(path, candidate);
        return candidate;
    }
}