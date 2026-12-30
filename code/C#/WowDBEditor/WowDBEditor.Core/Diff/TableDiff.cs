using System.Data;
using System.Globalization;
using System.Text;

namespace WowDBEditor.Core.Diff;

public enum DiffAlign
{
    /// <summary>按 ID 列对齐（推荐，能容忍行序不同）。</summary>
    ById,
    /// <summary>按行号对齐（ID 列不可用或顺序就是语义时使用）。</summary>
    ByIndex
}

public sealed class TableSideInfo
{
    public string Path { get; init; }
    public string Format { get; init; }
    public int Rows { get; init; }
    public int Columns { get; init; }
    public int RecordSize { get; init; }
    public string Build { get; init; }
    public string TableName { get; init; }
    public bool HasDefinition { get; init; }
    public bool IsGeneric { get; init; }
}

public enum RowDiffKind
{
    Added,
    Removed,
    Modified
}

public sealed class CellDiff
{
    public string Column { get; init; }
    public object ValueA { get; init; }
    public object ValueB { get; init; }
    /// <summary>该列只在 A 或只在 B 里存在。</summary>
    public bool OnlyInA { get; init; }
    public bool OnlyInB { get; init; }

    public string TextA => Format(ValueA);
    public string TextB => Format(ValueB);

    internal static string Format(object value)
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
}

public sealed class RowDiff
{
    public RowDiffKind Kind { get; init; }
    public string Id { get; init; }
    /// <summary>A 里的行号（从 1 开始；不存在为 0）。</summary>
    public int IndexA { get; init; }
    public int IndexB { get; init; }
    public List<CellDiff> Cells { get; init; } = new();

    public string KindText => Kind switch
    {
        RowDiffKind.Added => "新增",
        RowDiffKind.Removed => "删除",
        _ => "修改"
    };

    /// <summary>一句话摘要，例如 "Name_0: 火球术 → 火球术X；Speed: 1 → 2"。</summary>
    public string Summary(int maxCells = 4)
    {
        if (Cells.Count == 0)
            return Kind == RowDiffKind.Added ? "(整行新增)" : Kind == RowDiffKind.Removed ? "(整行删除)" : "";
        var parts = Cells.Take(maxCells)
            .Select(c => $"{c.Column}: {Short(c.TextA)} → {Short(c.TextB)}");
        var text = string.Join("；", parts);
        if (Cells.Count > maxCells)
            text += $" …（共 {Cells.Count} 处）";
        return text;
    }

    private static string Short(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "(空)";
        text = text.Replace("\r", " ").Replace("\n", " ");
        return text.Length <= 40 ? text : text[..40] + "…";
    }
}

public sealed class DiffReport
{
    public TableSideInfo A { get; init; }
    public TableSideInfo B { get; init; }
    public DiffAlign Align { get; init; }
    public List<string> ColumnsOnlyInA { get; init; } = new();
    public List<string> ColumnsOnlyInB { get; init; } = new();
    /// <summary>每个共同列有多少个单元格不同（列名 → 次数），按次数降序。</summary>
    public List<KeyValuePair<string, int>> ColumnChangeCounts { get; init; } = new();
    public List<RowDiff> Rows { get; init; } = new();
    public int CommonRows { get; init; }
    public int DuplicateIdRows { get; init; }

    public int AddedCount => Rows.Count(r => r.Kind == RowDiffKind.Added);
    public int RemovedCount => Rows.Count(r => r.Kind == RowDiffKind.Removed);
    public int ModifiedCount => Rows.Count(r => r.Kind == RowDiffKind.Modified);
    public int CellChangeCount => Rows.Sum(r => r.Cells.Count);
    public bool Identical => AddedCount == 0 && RemovedCount == 0 && ModifiedCount == 0 &&
                             ColumnsOnlyInA.Count == 0 && ColumnsOnlyInB.Count == 0;

    public string Headline =>
        $"{Path.GetFileName(A.Path)} ↔ {Path.GetFileName(B.Path)}：" +
        $"新增 {AddedCount} 行、删除 {RemovedCount} 行、修改 {ModifiedCount} 行（{CellChangeCount} 处字段差异）" +
        (ColumnsOnlyInA.Count + ColumnsOnlyInB.Count > 0
            ? $"，列差异 {ColumnsOnlyInA.Count + ColumnsOnlyInB.Count} 个"
            : "");

    public string ToText(int maxRows = 200)
    {
        var sb = new StringBuilder();
        sb.AppendLine(Headline);
        sb.AppendLine($"A: {A.Path}");
        sb.AppendLine($"   {A.Format}  行 {A.Rows:N0}  列 {A.Columns}  记录 {A.RecordSize}B" +
                      (A.Build != null ? $"  BUILD {A.Build}" : "") +
                      (A.HasDefinition ? "" : "  （无定义）"));
        sb.AppendLine($"B: {B.Path}");
        sb.AppendLine($"   {B.Format}  行 {B.Rows:N0}  列 {B.Columns}  记录 {B.RecordSize}B" +
                      (B.Build != null ? $"  BUILD {B.Build}" : "") +
                      (B.HasDefinition ? "" : "  （无定义）"));
        sb.AppendLine($"对齐方式: {(Align == DiffAlign.ById ? "按 ID" : "按行序")}    共同行 {CommonRows:N0}" +
                      (DuplicateIdRows > 0 ? $"    重复 ID {DuplicateIdRows} 行（按出现次序配对）" : ""));

        if (ColumnsOnlyInA.Count > 0)
            sb.AppendLine("只在 A 里的列: " + string.Join(", ", ColumnsOnlyInA));
        if (ColumnsOnlyInB.Count > 0)
            sb.AppendLine("只在 B 里的列: " + string.Join(", ", ColumnsOnlyInB));
        if (ColumnChangeCounts.Count > 0)
            sb.AppendLine("差异最多的列: " + string.Join("，",
                ColumnChangeCounts.Take(10).Select(kv => $"{kv.Key} {kv.Value} 处")));

        if (Rows.Count == 0)
        {
            sb.AppendLine("数据完全一致。");
            return sb.ToString();
        }

        sb.AppendLine();
        foreach (var row in Rows.Take(maxRows))
        {
            var where = row.IndexA > 0 ? $"A#{row.IndexA}" : $"B#{row.IndexB}";
            sb.AppendLine($"[{row.KindText}] ID {row.Id} ({where})  {row.Summary()}");
        }
        if (Rows.Count > maxRows)
            sb.AppendLine($"… 其余 {Rows.Count - maxRows:N0} 行差异未展开（可导出完整报告）");

        return sb.ToString();
    }

    /// <summary>逐条差异导出 CSV，Excel 可直接打开。</summary>
    public string ToCsv()
    {
        var sb = new StringBuilder();
        sb.AppendLine("类型,ID,A行号,B行号,列,A值,B值");
        foreach (var row in Rows)
        {
            if (row.Cells.Count == 0)
            {
                sb.AppendLine(string.Join(",", new[]
                {
                    row.KindText, Escape(row.Id), row.IndexA.ToString(), row.IndexB.ToString(), "", "", ""
                }));
                continue;
            }

            foreach (var cell in row.Cells)
            {
                sb.AppendLine(string.Join(",", new[]
                {
                    row.KindText, Escape(row.Id), row.IndexA.ToString(), row.IndexB.ToString(),
                    Escape(cell.Column), Escape(cell.TextA), Escape(cell.TextB)
                }));
            }
        }
        return sb.ToString();
    }

    private static string Escape(string value)
    {
        value ??= "";
        return value.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;
    }
}

public static class TableComparer
{
    public sealed class Options
    {
        public DiffAlign Align { get; init; } = DiffAlign.ById;
        /// <summary>最多收集多少处单元格差异，超过就停止（防止超宽表把内存吃满）。</summary>
        public int MaxCellChanges { get; init; } = 500_000;
        /// <summary>只在单侧存在的列，是否也按差异列出（默认只列列名，不逐行展开）。</summary>
        public bool CompareExtraColumns { get; init; } = true;
    }

    public static DiffReport Compare(string pathA, string pathB, DefinitionService definitions,
        string buildA = null, string buildB = null, Options options = null)
    {
        options ??= new Options();
        using var tableA = DbTable.Open(pathA, definitions, buildA);
        using var tableB = DbTable.Open(pathB, definitions, buildB);
        return Compare(tableA, tableB, options);
    }

    public static DiffReport Compare(DbTable tableA, DbTable tableB, Options options = null)
    {
        options ??= new Options();
        var dataA = tableA.CreateDataTable();
        var dataB = tableB.CreateDataTable();

        var columnsA = tableA.Columns.Select(c => c.Key).ToList();
        var columnsB = tableB.Columns.Select(c => c.Key).ToList();
        var setA = new HashSet<string>(columnsA, StringComparer.OrdinalIgnoreCase);
        var setB = new HashSet<string>(columnsB, StringComparer.OrdinalIgnoreCase);

        var onlyA = columnsA.Where(c => !setB.Contains(c)).ToList();
        var onlyB = columnsB.Where(c => !setA.Contains(c)).ToList();

        // 共同列，顺序按 A 的列序
        var common = columnsA.Where(c => setB.Contains(c)).ToList();

        var idKeyA = tableA.IdColumn?.Key;
        var idKeyB = tableB.IdColumn?.Key;

        var rowsA = dataA.Rows.Cast<DataRow>().Where(r => r.RowState != DataRowState.Deleted).ToList();
        var rowsB = dataB.Rows.Cast<DataRow>().Where(r => r.RowState != DataRowState.Deleted).ToList();

        // 配对：ById 用 (ID, 第几次出现) 做键；ByIndex 直接按下标。
        var pairs = new List<(int IndexA, int IndexB)>();
        var duplicates = 0;

        if (options.Align == DiffAlign.ById && idKeyA != null && idKeyB != null)
        {
            var buckets = new Dictionary<string, Queue<int>>(StringComparer.Ordinal);
            for (var i = 0; i < rowsB.Count; i++)
            {
                var key = MakeKey(rowsB[i], idKeyB);
                if (!buckets.TryGetValue(key, out var queue))
                    buckets[key] = queue = new Queue<int>();
                queue.Enqueue(i);
            }

            var usedInA = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < rowsA.Count; i++)
            {
                var key = MakeKey(rowsA[i], idKeyA);
                if (!usedInA.Add(key))
                    duplicates++;
                if (buckets.TryGetValue(key, out var queue) && queue.Count > 0)
                    pairs.Add((i, queue.Dequeue()));
            }
        }
        else
        {
            var common2 = Math.Min(rowsA.Count, rowsB.Count);
            for (var i = 0; i < common2; i++)
                pairs.Add((i, i));
        }

        var matchedA = new HashSet<int>(pairs.Select(p => p.IndexA));
        var matchedB = new HashSet<int>(pairs.Select(p => p.IndexB));

        var rowDiffs = new List<RowDiff>();
        var columnCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var cellBudget = options.MaxCellChanges;

        foreach (var (indexA, indexB) in pairs)
        {
            var rowA = rowsA[indexA];
            var rowB = rowsB[indexB];
            var cells = new List<CellDiff>();

            foreach (var column in common)
            {
                if (cellBudget <= 0)
                    break;
                var valueA = SafeGet(rowA, column);
                var valueB = SafeGet(rowB, column);
                if (ValuesEqual(valueA, valueB))
                    continue;
                cells.Add(new CellDiff { Column = column, ValueA = valueA, ValueB = valueB });
                columnCounts[column] = columnCounts.TryGetValue(column, out var n) ? n + 1 : 1;
                cellBudget--;
            }

            if (options.CompareExtraColumns && cellBudget > 0)
            {
                foreach (var column in onlyA)
                {
                    var value = SafeGet(rowA, column);
                    if (IsDefault(value))
                        continue;
                    cells.Add(new CellDiff { Column = column, ValueA = value, OnlyInA = true });
                    columnCounts[column] = columnCounts.TryGetValue(column, out var n) ? n + 1 : 1;
                    cellBudget--;
                }

                foreach (var column in onlyB)
                {
                    var value = SafeGet(rowB, column);
                    if (IsDefault(value))
                        continue;
                    cells.Add(new CellDiff { Column = column, ValueB = value, OnlyInB = true });
                    columnCounts[column] = columnCounts.TryGetValue(column, out var n) ? n + 1 : 1;
                    cellBudget--;
                }
            }

            if (cells.Count == 0)
                continue;

            rowDiffs.Add(new RowDiff
            {
                Kind = RowDiffKind.Modified,
                Id = MakeKey(rowA, idKeyA ?? idKeyB),
                IndexA = indexA + 1,
                IndexB = indexB + 1,
                Cells = cells
            });
        }

        for (var i = 0; i < rowsA.Count; i++)
        {
            if (matchedA.Contains(i))
                continue;
            rowDiffs.Add(new RowDiff
            {
                Kind = RowDiffKind.Removed,
                Id = MakeKey(rowsA[i], idKeyA ?? idKeyB),
                IndexA = i + 1,
                Cells = onlyA.Where(c => !IsDefault(SafeGet(rowsA[i], c)))
                    .Select(c => new CellDiff { Column = c, ValueA = SafeGet(rowsA[i], c), OnlyInA = true })
                    .ToList()
            });
        }

        for (var i = 0; i < rowsB.Count; i++)
        {
            if (matchedB.Contains(i))
                continue;
            rowDiffs.Add(new RowDiff
            {
                Kind = RowDiffKind.Added,
                Id = MakeKey(rowsB[i], idKeyB ?? idKeyA),
                IndexB = i + 1,
                Cells = onlyB.Where(c => !IsDefault(SafeGet(rowsB[i], c)))
                    .Select(c => new CellDiff { Column = c, ValueB = SafeGet(rowsB[i], c), OnlyInB = true })
                    .ToList()
            });
        }

        rowDiffs.Sort((x, y) =>
        {
            var byKind = x.Kind.CompareTo(y.Kind);
            if (byKind != 0)
                return byKind;
            return string.Compare(x.Id, y.Id, StringComparison.OrdinalIgnoreCase);
        });

        return new DiffReport
        {
            A = new TableSideInfo
            {
                Path = tableA.FilePath,
                Format = tableA.Format,
                Rows = rowsA.Count,
                Columns = columnsA.Count,
                RecordSize = tableA.RecordSize,
                Build = tableA.BuildString,
                TableName = tableA.TableName,
                HasDefinition = tableA.Definition.columnDefinitions != null && tableA.Definition.columnDefinitions.Count > 0,
                IsGeneric = tableA.IsGeneric
            },
            B = new TableSideInfo
            {
                Path = tableB.FilePath,
                Format = tableB.Format,
                Rows = rowsB.Count,
                Columns = columnsB.Count,
                RecordSize = tableB.RecordSize,
                Build = tableB.BuildString,
                TableName = tableB.TableName,
                HasDefinition = tableB.Definition.columnDefinitions != null && tableB.Definition.columnDefinitions.Count > 0,
                IsGeneric = tableB.IsGeneric
            },
            Align = options.Align,
            ColumnsOnlyInA = onlyA,
            ColumnsOnlyInB = onlyB,
            ColumnChangeCounts = columnCounts.OrderByDescending(kv => kv.Value).ToList(),
            Rows = rowDiffs,
            CommonRows = pairs.Count,
            DuplicateIdRows = duplicates
        };
    }

    private static object SafeGet(DataRow row, string column)
    {
        if (!row.Table.Columns.Contains(column))
            return null;
        var value = row[column];
        return value is DBNull ? null : value;
    }

    private static string MakeKey(DataRow row, string idColumn)
    {
        var value = idColumn != null ? SafeGet(row, idColumn) : null;
        return value == null ? "" : Convert.ToString(value, CultureInfo.InvariantCulture);
    }

    private static bool IsDefault(object value)
    {
        if (value == null)
            return true;
        return value switch
        {
            string s => s.Length == 0,
            float f => f == 0f,
            double d => d == 0d,
            sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDecimal(value, CultureInfo.InvariantCulture) == 0m,
            _ => false
        };
    }

    private static bool ValuesEqual(object a, object b)
    {
        if (a == null && b == null)
            return true;
        if (a == null || b == null)
            return false;
        if (a is string sa && b is string sb)
            return string.Equals(sa, sb, StringComparison.Ordinal);
        if (IsNumeric(a) && IsNumeric(b))
        {
            try
            {
                return Convert.ToDecimal(a, CultureInfo.InvariantCulture) ==
                       Convert.ToDecimal(b, CultureInfo.InvariantCulture);
            }
            catch
            {
                // 超出 decimal 范围就退回字符串比较
            }
        }
        return a.Equals(b);
    }

    private static bool IsNumeric(object value) =>
        value is sbyte or byte or short or ushort or int or uint or long or ulong or float or double or decimal;
}