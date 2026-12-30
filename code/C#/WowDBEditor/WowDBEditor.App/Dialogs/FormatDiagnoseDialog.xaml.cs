using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using WowDBEditor.Core;

namespace WowDBEditor.App.Dialogs;

/// <summary>诊断对话框关闭后的结果（仅在“打开文件前”流程里使用）。</summary>
public enum FormatDialogAction
{
    Closed,
    RepairedAndOpen,
    OpenAsIs,
}

/// <summary>文件头明细表的一行。</summary>
public sealed class FormatHeaderRow
{
    public string Offset { get; init; }
    public string FieldName { get; init; }
    public string Declared { get; init; }
    public string Expected { get; init; }
    public string State { get; init; }
    public string Note { get; init; }
    public bool IsBad { get; init; }
    public bool IsFixed { get; init; }

    public Brush DeclaredBrush => IsBad ? FormatDiagnoseDialog.BadBrush : FormatDiagnoseDialog.NormalBrush;
    public Brush ExpectedBrush => IsBad ? FormatDiagnoseDialog.BadBrush : FormatDiagnoseDialog.FixedBrush;
    public Brush StateBrush => IsBad ? FormatDiagnoseDialog.BadBrush
        : IsFixed ? FormatDiagnoseDialog.FixedBrush : FormatDiagnoseDialog.OkBrush;
    public Brush NoteBrush => IsBad ? FormatDiagnoseDialog.BadBrush : FormatDiagnoseDialog.MutedBrush;
    public FontWeight ValueWeight => IsBad ? FontWeights.Bold : FontWeights.Normal;
}

/// <summary>校验依据的一条。</summary>
public sealed class FormatCheckRow
{
    public string Glyph { get; init; }
    public string Text { get; init; }
    public Brush Brush { get; init; }
}

/// <summary>
/// DBC 文件格式诊断专用窗口：把 WDBC 文件头 20 字节逐项摊开给用户看
/// （文件里写的 / 应为 / 状态 / 说明）、画出文件结构条、指出错误在哪个字段哪个偏移、
/// 给出修复方案和校验依据，并可直接在这里修复（只改文件头，先备份 .bak）。
/// </summary>
public partial class FormatDiagnoseDialog : Window
{
    internal static readonly Brush OkBrush = Freeze(Color.FromRgb(0x9E, 0xCE, 0x6A));
    internal static readonly Brush FixedBrush = Freeze(Color.FromRgb(0x7A, 0xA2, 0xF7));
    internal static readonly Brush BadBrush = Freeze(Color.FromRgb(0xF7, 0x76, 0x8E));
    internal static readonly Brush WarnBrush = Freeze(Color.FromRgb(0xE0, 0xAF, 0x68));
    internal static readonly Brush NormalBrush = Freeze(Color.FromRgb(0xE6, 0xE6, 0xF0));
    internal static readonly Brush MutedBrush = Freeze(Color.FromRgb(0x9A, 0x9A, 0xB5));

    private static readonly Brush HeaderSegBrush = Freeze(Color.FromRgb(0x7A, 0xA2, 0xF7));
    private static readonly Brush RecordSegBrush = Freeze(Color.FromRgb(0xBB, 0x9A, 0xF7));
    private static readonly Brush StringSegBrush = Freeze(Color.FromRgb(0x73, 0xDA, 0xCA));
    private static readonly Brush TailSegBrush = Freeze(Color.FromRgb(0xF7, 0x76, 0x8E));
    private static readonly Brush TrackBrush = Freeze(Color.FromRgb(0x2A, 0x2A, 0x40));

    private readonly bool openMode;
    private string path;
    private WdbcFormatReport report;
    private string lastRepairNote;

    /// <summary>修复成功后置为 true（菜单模式用它通知主窗口重新加载当前文件）。</summary>
    public bool Repaired { get; private set; }
    /// <summary>本次对话框里实际修过的文件路径。</summary>
    public List<string> RepairedPaths { get; } = new();
    public string RepairSummary { get; private set; }
    public string BackupPath { get; private set; }
    public FormatDialogAction Action { get; private set; } = FormatDialogAction.Closed;

    private static Brush Freeze(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    public FormatDiagnoseDialog(string path, bool openMode = false)
    {
        InitializeComponent();
        this.openMode = openMode;
        this.path = path ?? "";
        PathBox.Text = this.path;
        HeaderGrid.RowHeight = double.NaN;
        HeaderGrid.MinRowHeight = 30;

        if (openMode)
        {
            Title = "发现文件格式问题 — 可以修复";
            BrowseButton.Visibility = Visibility.Collapsed;
            OpenAsIsButton.Visibility = Visibility.Visible;
            RepairButton.Content = "修复并打开";
            CloseButton.Content = "取消";
        }
        else
        {
            Title = "DBC 文件格式诊断";
            RepairButton.Content = "修复并保存";
            CloseButton.Content = "关闭";
        }

        Loaded += (_, _) => Analyze();
    }

    // ───────────────────────────── 诊断与渲染 ─────────────────────────────

    private void Analyze()
    {
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            report = WdbcFormatRepair.Inspect(path);
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        RenderReport();
    }

    private void RenderReport()
    {
        if (report == null)
            return;

        var formatOk = report.Format == WdbcFormatRepair.Magic;
        FormatValue.Text = formatOk ? "WDBC" : (string.IsNullOrEmpty(report.Format) ? "未知" : report.Format);
        FormatValue.Foreground = formatOk ? NormalBrush : BadBrush;
        SizeValue.Text = $"{report.FileLength:N0} B";
        RowsValue.Text = report.Rows.ToString("N0");
        FieldsValue.Text = formatOk && report.NewFields != report.Fields
            ? $"{report.Fields} → {report.NewFields}"
            : (formatOk ? report.Fields.ToString("N0") : "—");
        FieldsValue.Foreground = formatOk && report.NewFields != report.Fields ? FixedBrush : NormalBrush;
        RecordSizeValue.Text = formatOk ? $"{report.RecordSize} B" : "—";
        StringSizeValue.Text = formatOk ? $"{report.StringSize:N0} B" : "—";

        // 状态横幅
        Brush statusBrush;
        string title, detail;
        if (!formatOk)
        {
            statusBrush = report.Status == WdbcFormatStatus.NotWdbc ? MutedBrush : BadBrush;
            title = report.Status == WdbcFormatStatus.NotWdbc ? "不是 WDBC 格式 / 无法读取" : "读取失败";
            detail = report.Reason ?? "";
        }
        else if (report.Status == WdbcFormatStatus.Healthy)
        {
            statusBrush = OkBrush;
            title = lastRepairNote != null ? "已修复 — 现在格式正常" : "格式正常 — 无需修复";
            detail = report.Reason ?? "表头一致，无需修复";
        }
        else if (report.Status == WdbcFormatStatus.Repairable)
        {
            statusBrush = WarnBrush;
            title = $"{report.IssueText} — 可以修复";
            detail = $"{report.Summary}。文件里的记录区和字符串块是完整的，只改文件头就能恢复。";
        }
        else
        {
            statusBrush = BadBrush;
            title = lastRepairNote != null ? "已修复，但仍有无法自动修复的问题" : "无法自动修复";
            detail = report.Reason ?? "";
        }
        BannerStatus.Text = title;
        BannerStatus.Foreground = statusBrush;
        BannerBorder.BorderBrush = statusBrush;
        BannerDetail.Text = detail;

        RepairNoteText.Text = lastRepairNote ?? "";
        RepairNoteText.Visibility = lastRepairNote != null ? Visibility.Visible : Visibility.Collapsed;

        HeaderGrid.ItemsSource = BuildHeaderRows(report);
        ChecksList.ItemsSource = BuildChecks(report);
        LocationText.Text = BuildLocation(report);
        PlanText.Text = BuildPlan(report);
        PlanDetailText.Text = BuildPlanDetail(report);

        RepairButton.IsEnabled = report.CanFix;
        BackupBox.IsEnabled = report.CanFix;
        DrawLayout();
        DrawLegend();
    }

    private static string Bytes(long n) => $"{n:N0} 字节";

    private static string Signed(long n) => n > 0 ? $"+{n:N0}" : n.ToString("N0");

    private static long DeclaredTotal(WdbcFormatReport r) =>
        WdbcFormatRepair.HeaderSize + (long)r.Rows * r.RecordSize + r.StringSize;

    private List<FormatHeaderRow> BuildHeaderRows(WdbcFormatReport r)
    {
        var rows = new List<FormatHeaderRow>();
        if (r.Format != WdbcFormatRepair.Magic)
        {
            rows.Add(new FormatHeaderRow
            {
                Offset = "0x00",
                FieldName = "魔数",
                Declared = string.IsNullOrEmpty(r.Format) ? "（不足 4 字节）" : r.Format,
                Expected = "WDBC",
                State = "错误",
                Note = r.Reason ?? "文件开头 4 个字节不是 WDBC",
                IsBad = true,
            });
            return rows;
        }

        var total = DeclaredTotal(r);
        var diff = r.FileLength - total;

        // 魔数
        rows.Add(new FormatHeaderRow
        {
            Offset = "0x00", FieldName = "魔数",
            Declared = r.Format, Expected = "WDBC",
            State = "正常", Note = "文件开头 4 个字节的标识（ASCII \"WDBC\"）",
        });

        // 记录条数
        var rowsBad = r.NewRows != r.Rows;
        rows.Add(new FormatHeaderRow
        {
            Offset = "0x04", FieldName = "记录条数",
            Declared = r.Rows.ToString("N0"), Expected = r.NewRows.ToString("N0"),
            State = rowsBad ? "错误" : "正常",
            Note = rowsBad
                ? $"按文件长度推算应为 {r.NewRows:N0} 行（文件里写的是 {r.Rows:N0}）"
                : "与文件布局吻合",
            IsBad = rowsBad,
        });

        // 字段数
        var fieldsBad = r.NewFields != r.Fields;
        string fieldsNote;
        if (fieldsBad)
            fieldsNote = $"记录长度 {r.RecordSize} ÷ 4 = {r.NewFields} 列；多出来的 {r.NewFields - r.Fields} 列有非零数据";
        else if (r.RecordSize % 4 == 0 && r.Fields > r.RecordSize / 4)
            fieldsNote = $"混合列宽表（{r.Fields} 列多于 {r.RecordSize / 4} 个 4 字节槽位）";
        else if (r.RecordSize % 4 != 0)
            fieldsNote = "混合列宽表（记录长度不是 4 的倍数）";
        else
            fieldsNote = $"4 字节定长表：{r.RecordSize} ÷ 4 = {r.RecordSize / 4} 列，与这里一致";
        rows.Add(new FormatHeaderRow
        {
            Offset = "0x08", FieldName = "字段数",
            Declared = r.Fields.ToString("N0"), Expected = r.NewFields.ToString("N0"),
            State = fieldsBad ? "错误" : "正常",
            Note = fieldsNote,
            IsBad = fieldsBad,
        });

        // 记录长度
        var sizeBad = r.NewRecordSize != r.RecordSize;
        string sizeNote;
        if (sizeBad)
            sizeNote = $"按 (文件长度 − 20 − 字符串块) ÷ 记录条数 推算应为 {r.NewRecordSize} 字节";
        else if (r.RecordSize % 4 == 0)
            sizeNote = $"每条记录 {r.RecordSize} 字节（{r.RecordSize / 4} 个 4 字节槽位）";
        else
            sizeNote = $"每条记录 {r.RecordSize} 字节（混合列宽）";
        rows.Add(new FormatHeaderRow
        {
            Offset = "0x0C", FieldName = "记录长度",
            Declared = $"{r.RecordSize} B", Expected = $"{r.NewRecordSize} B",
            State = sizeBad ? "错误" : "正常",
            Note = sizeNote,
            IsBad = sizeBad,
        });

        // 字符串块大小
        var strBad = r.NewStringSize != r.StringSize;
        string strNote;
        if (strBad)
            strNote = $"按文件剩余长度推算应为 {r.NewStringSize:N0} 字节";
        else
            strNote = r.StringSize == 0 ? "没有字符串块" : "字符串区末尾以 0x00 结束";
        rows.Add(new FormatHeaderRow
        {
            Offset = "0x10", FieldName = "字符串块大小",
            Declared = $"{r.StringSize:N0} B", Expected = $"{r.NewStringSize:N0} B",
            State = strBad ? "错误" : "正常",
            Note = strNote,
            IsBad = strBad,
        });

        // 计算出的总长度
        var totalOk = total == r.FileLength;
        rows.Add(new FormatHeaderRow
        {
            Offset = "0x14", FieldName = "文件总长",
            Declared = $"{total:N0} B", Expected = $"{r.FileLength:N0} B",
            State = totalOk ? "一致" : "不一致",
            Note = totalOk
                ? "20 + 行数 × 记录长度 + 字符串块，正好等于文件大小"
                : (diff > 0
                    ? $"文件比声明多 {diff:N0} 字节（尾部填充或某项写小了）"
                    : $"文件比声明少 {(-diff):N0} 字节（文件不完整或某项写大了）"),
            IsBad = !totalOk,
        });

        // 修复后把待改的字段标成“已修正”颜色差：不需要额外行
        return rows;
    }

    private string BuildLocation(WdbcFormatReport r)
    {
        if (r.Format != WdbcFormatRepair.Magic)
            return r.Reason ?? "文件开头不是 WDBC 标识，不是标准 DBC 文件。";

        switch (r.Kind)
        {
            case WdbcRepairKind.Fields:
                return $"文件头 0x08（第 9–12 字节）· 字段数：文件里写的是 {r.Fields}，应为 {r.NewFields}。\n" +
                       $"依据：每条记录 {r.RecordSize} 字节 ÷ 4 = {r.RecordSize / 4} 列，记录条数和字符串块大小都对得上，只差这一个数。";
            case WdbcRepairKind.Rows:
                return $"文件头 0x04（第 5–8 字节）· 记录条数：文件里写的是 {r.Rows:N0}，应为 {r.NewRows:N0}。\n" +
                       "依据：按文件长度 ÷ 每条记录长度推算，多出来 / 少掉的行数和字段数据都能对上。";
            case WdbcRepairKind.RecordSize:
                return $"文件头 0x0C（第 13–16 字节）· 记录长度：文件里写的是 {r.RecordSize} 字节，应为 {r.NewRecordSize} 字节。\n" +
                       "依据：(文件长度 − 20 − 字符串块) ÷ 记录条数 能整除，且和字段数吻合。";
            case WdbcRepairKind.StringSize:
                return $"文件头 0x10（第 17–20 字节）· 字符串块大小：文件里写的是 {r.StringSize:N0} 字节，应为 {r.NewStringSize:N0} 字节。\n" +
                       "依据：记录区之后剩下的字节正好构成一个以 0x00 结尾的合法字符串块。";
            case WdbcRepairKind.TrailingPadding:
                return $"文件末尾：最后 {r.TrimBytes:N0} 字节（偏移 0x{r.FileLength - r.TrimBytes:X} 起）全是 0x00 的多余填充。\n" +
                       "依据：按头部声明的 20 + 行数 × 记录长度 + 字符串块 计算，文件正好多出这一段全零字节。";
        }

        if (r.Status == WdbcFormatStatus.Healthy)
        {
            var total = DeclaredTotal(r);
            return $"没有错误。\n20（文件头）+ {r.Rows:N0} × {r.RecordSize}（记录区）+ {r.StringSize:N0}（字符串块）= {total:N0} 字节，与文件实际大小完全一致。";
        }

        return r.Reason ?? "无法确定错误位置。";
    }

    private string BuildPlan(WdbcFormatReport r)
    {
        if (!r.CanFix)
        {
            if (r.Status == WdbcFormatStatus.Healthy)
                return "无需修复：文件头声明和实际布局一致。";
            return r.Reason ?? "无法自动判定正确结构，不做修改。";
        }

        var items = new List<string>();
        if (r.NewRows != r.Rows)
            items.Add($"① 记录条数：{r.Rows:N0} → {r.NewRows:N0}（改文件头偏移 0x04）");
        if (r.NewFields != r.Fields)
            items.Add($"② 字段数：{r.Fields} → {r.NewFields}（改文件头偏移 0x08）");
        if (r.NewRecordSize != r.RecordSize)
            items.Add($"{ChineseNo(items.Count + 1)} 记录长度：{r.RecordSize} → {r.NewRecordSize}（改文件头偏移 0x0C）");
        if (r.NewStringSize != r.StringSize)
            items.Add($"{ChineseNo(items.Count + 1)} 字符串块大小：{r.StringSize:N0} → {r.NewStringSize:N0}（改文件头偏移 0x10）");
        if (r.TrimBytes > 0)
            items.Add($"{ChineseNo(items.Count + 1)} 截掉文件末尾 {r.TrimBytes:N0} 字节的全零填充（从偏移 0x{r.FileLength - r.TrimBytes:X} 到文件结尾）");
        items.Add("其他内容一字不改：记录区、字符串块原样保留。");
        return string.Join("\n", items);
    }

    private static string ChineseNo(int n) => n switch
    {
        1 => "①", 2 => "②", 3 => "③", 4 => "④", 5 => "⑤", 6 => "⑥", _ => $"{n}."
    };

    private string BuildPlanDetail(WdbcFormatReport r)
    {
        if (!r.CanFix)
            return r.Status == WdbcFormatStatus.Healthy
                ? "这个文件不需要修复。"
                : "为了避免把好好的数据改坏，这种情况只报告、不动手。";

        var changed = 0;
        if (r.NewRows != r.Rows) changed++;
        if (r.NewFields != r.Fields) changed++;
        if (r.NewRecordSize != r.RecordSize) changed++;
        if (r.NewStringSize != r.StringSize) changed++;

        var parts = new List<string>();
        parts.Add(changed > 0 ? $"只改文件头 20 字节里的 {changed} 个数字" : "不改文件头");
        if (r.TrimBytes > 0)
            parts.Add($"截掉尾部 {r.TrimBytes:N0} 字节全零填充");
        parts.Add("记录区和字符串块一个字节都不动");
        parts.Add("写之前先把原文件备份为 .bak（已有同名备份时追加时间戳）");
        return string.Join("；", parts) + "。";
    }

    private List<FormatCheckRow> BuildChecks(WdbcFormatReport r)
    {
        var list = new List<FormatCheckRow>();
        if (r.Format != WdbcFormatRepair.Magic)
        {
            list.Add(new FormatCheckRow { Glyph = "✗", Text = r.Reason ?? "不是 WDBC 文件", Brush = BadBrush });
            return list;
        }

        var total = DeclaredTotal(r);
        var diff = r.FileLength - total;
        if (total == r.FileLength)
        {
            list.Add(new FormatCheckRow
            {
                Glyph = "✓",
                Text = $"长度校验：20 + {r.Rows:N0} × {r.RecordSize} + {r.StringSize:N0} = {total:N0} 字节，与文件实际大小 {r.FileLength:N0} 字节一致",
                Brush = OkBrush,
            });
        }
        else
        {
            list.Add(new FormatCheckRow
            {
                Glyph = "✗",
                Text = $"长度校验：20 + {r.Rows:N0} × {r.RecordSize} + {r.StringSize:N0} = {total:N0} 字节 ≠ 文件实际 {r.FileLength:N0} 字节（差 {Signed(diff)} 字节）",
                Brush = BadBrush,
            });
        }

        if (r.RecordSize % 4 == 0)
        {
            var four = r.RecordSize / 4;
            if (r.Fields == four)
                list.Add(new FormatCheckRow
                {
                    Glyph = "✓",
                    Text = $"记录长度 {r.RecordSize} ÷ 4 = {four}，与头部字段数 {r.Fields} 一致（4 字节定长表）",
                    Brush = OkBrush,
                });
            else if (r.Kind == WdbcRepairKind.Fields)
                list.Add(new FormatCheckRow
                {
                    Glyph = "✗",
                    Text = $"记录长度 {r.RecordSize} ÷ 4 = {four} 列，但头部字段数写的是 {r.Fields}（少 {four - r.Fields} 列）",
                    Brush = BadBrush,
                });
            else
                list.Add(new FormatCheckRow
                {
                    Glyph = "✓",
                    Text = $"记录长度 {r.RecordSize} 字节，头部 {r.Fields} 列（混合列宽表：列数多于 {four} 个 4 字节槽位，长度自洽，不动它）",
                    Brush = OkBrush,
                });
        }
        else
        {
            list.Add(new FormatCheckRow
            {
                Glyph = "✓",
                Text = $"记录长度 {r.RecordSize} 字节不是 4 的倍数 → 混合列宽表（{r.Fields} 列），长度自洽，不动它",
                Brush = OkBrush,
            });
        }

        foreach (var c in r.Checks ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(c))
                continue;
            list.Add(new FormatCheckRow { Glyph = "✓", Text = c, Brush = OkBrush });
        }

        if (r.Status == WdbcFormatStatus.Unrepairable && r.Kind == WdbcRepairKind.None)
            list.Add(new FormatCheckRow { Glyph = "✗", Text = "结论：" + r.Reason, Brush = BadBrush });

        return list;
    }

    // ───────────────────────────── 文件结构条 ─────────────────────────────

    private void LayoutCanvas_SizeChanged(object sender, SizeChangedEventArgs e) => DrawLayout();

    private void DrawLayout()
    {
        if (LayoutCanvas == null || report == null)
            return;

        LayoutCanvas.Children.Clear();
        var w = LayoutCanvas.ActualWidth;
        if (w <= 10)
            return;
        const double h = 26;
        const double top = 8;

        LayoutCanvas.Children.Add(new Border
        {
            Width = w, Height = h, CornerRadius = new CornerRadius(4), Background = TrackBrush,
        });
        Canvas.SetLeft(LayoutCanvas.Children[^1], 0);
        Canvas.SetTop(LayoutCanvas.Children[^1], top);

        if (report.Format != WdbcFormatRepair.Magic || report.FileLength <= 0)
        {
            AddLabel("不是 WDBC 文件，无法画出布局", 12, top + 5, MutedBrush, w - 24);
            return;
        }

        var total = DeclaredTotal(report);
        var span = Math.Max(Math.Max(report.FileLength, total), 1);
        long recordArea = (long)report.Rows * report.RecordSize;
        long recStart = WdbcFormatRepair.HeaderSize;
        long recEnd = recStart + recordArea;
        long strEnd = recEnd + report.StringSize;

        // 文件头只有 20 字节，按比例几乎是 0 像素——固定给它 68 像素，其余按字节比例分配
        var headerW = Math.Min(68, w * 0.3);
        var restW = w - headerW;
        double Xb(long pos) => pos <= recStart
            ? headerW
            : headerW + (pos - recStart) * restW / Math.Max(span - recStart, 1);

        var headerBad = report.CanFix && report.Kind is WdbcRepairKind.Fields or WdbcRepairKind.Rows or WdbcRepairKind.RecordSize;
        var recordsBad = report.CanFix && report.Kind is WdbcRepairKind.Rows or WdbcRepairKind.RecordSize;
        var stringsBad = report.CanFix && report.Kind == WdbcRepairKind.StringSize;
        var tailBad = report.CanFix && report.Kind == WdbcRepairKind.TrailingPadding;

        AddSegPx(0, headerW, "文件头", HeaderSegBrush, headerBad, top, h, w);
        AddSegPx(Xb(recStart), Xb(recEnd), "记录区", RecordSegBrush, recordsBad, top, h, w);
        AddSegPx(Xb(recEnd), Xb(strEnd), "字符串块", StringSegBrush, stringsBad, top, h, w);

        if (report.FileLength > total)
            AddSegPx(Xb(total), Xb(report.FileLength), "尾部", TailSegBrush,
                tailBad || report.Status == WdbcFormatStatus.Unrepairable, top, h, w);
        else if (report.FileLength < total)
        {
            // 文件比声明的短：在文件实际结束的位置画一条红线
            var xEnd = Xb(report.FileLength);
            var marker = new Border { Width = 2, Height = h + 8, Background = BadBrush };
            Canvas.SetLeft(marker, Math.Max(0, xEnd - 1));
            Canvas.SetTop(marker, top - 4);
            LayoutCanvas.Children.Add(marker);
        }
    }

    private void AddSegPx(double x1, double x2, string name, Brush fill, bool bad, double top, double h,
        double canvasWidth)
    {
        var left = Math.Max(0, x1);
        var width = Math.Max(2, x2 - x1);
        if (left + width > canvasWidth)
            width = Math.Max(1, canvasWidth - left);

        var border = new Border
        {
            Width = width,
            Height = h,
            CornerRadius = new CornerRadius(3),
            Background = fill,
            BorderBrush = bad ? BadBrush : Brushes.Transparent,
            BorderThickness = new Thickness(bad ? 2 : 0),
            ToolTip = name + (bad ? "（出错位置）" : ""),
        };
        Canvas.SetLeft(border, left);
        Canvas.SetTop(border, top);
        LayoutCanvas.Children.Add(border);

        if (width >= 44)
            AddLabel(name, left + 5, top + 5, bad ? BadBrush : Brushes.White, width - 8, bold: bad);
    }

    private void AddLabel(string text, double left, double top, Brush brush, double maxWidth, bool bold = false)
    {
        var tb = new TextBlock
        {
            Text = text,
            Foreground = brush,
            FontSize = 11,
            FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = Math.Max(10, maxWidth),
            IsHitTestVisible = false,
        };
        Canvas.SetLeft(tb, left);
        Canvas.SetTop(tb, top);
        LayoutCanvas.Children.Add(tb);
    }
    private void DrawLegend()
    {
        LegendPanel.Children.Clear();
        if (report == null)
            return;

        if (report.Format != WdbcFormatRepair.Magic)
        {
            AddLegend(MutedBrush, "不是 WDBC 文件，无布局可显示", false);
            return;
        }

        long recordArea = (long)report.Rows * report.RecordSize;
        long recStart = WdbcFormatRepair.HeaderSize;
        long recEnd = recStart + recordArea;
        long strEnd = recEnd + report.StringSize;
        var total = strEnd;
        var headerBad = report.CanFix && report.Kind is WdbcRepairKind.Fields or WdbcRepairKind.Rows or WdbcRepairKind.RecordSize;
        var recordsBad = report.CanFix && report.Kind is WdbcRepairKind.Rows or WdbcRepairKind.RecordSize;
        var stringsBad = report.CanFix && report.Kind == WdbcRepairKind.StringSize;
        var tailBad = report.CanFix && report.Kind == WdbcRepairKind.TrailingPadding;

        AddLegend(HeaderSegBrush, $"文件头 20 字节（偏移 0x00–0x13）", headerBad);
        AddLegend(RecordSegBrush, $"记录区 {report.Rows:N0} 行 × {report.RecordSize} 字节 = {recordArea:N0} 字节（偏移 0x{recStart:X}–0x{Math.Max(recStart, recEnd - 1):X}）", recordsBad);
        AddLegend(StringSegBrush, $"字符串块 {report.StringSize:N0} 字节（偏移 0x{recEnd:X}–0x{Math.Max(recEnd, strEnd - 1):X}）", stringsBad);

        if (report.FileLength > total)
        {
            var extra = report.FileLength - total;
            AddLegend(TailSegBrush, $"尾部多余 {extra:N0} 字节（偏移 0x{total:X} 起）", tailBad || report.Status == WdbcFormatStatus.Unrepairable);
        }
        else if (report.FileLength < total)
        {
            AddLegend(TailSegBrush, $"文件比声明的短 {total - report.FileLength:N0} 字节（红线处是文件实际结尾）", true);
        }
    }

    private void AddLegend(Brush swatch, string text, bool bad)
    {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 0, 16, 4) };
        sp.Children.Add(new Border
        {
            Width = 10, Height = 10, CornerRadius = new CornerRadius(2), Background = swatch,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 5, 0),
        });
        sp.Children.Add(new TextBlock
        {
            Text = text + (bad ? "   ← 出错位置" : ""),
            Foreground = bad ? BadBrush : MutedBrush,
            FontSize = 12,
            FontWeight = bad ? FontWeights.SemiBold : FontWeights.Normal,
            VerticalAlignment = VerticalAlignment.Center,
        });
        LegendPanel.Children.Add(sp);
    }

    // ───────────────────────────── 按钮 ─────────────────────────────

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择要检查的 DBC / DB2 文件",
            Filter = "DBC / DB2 文件 (*.dbc;*.db2)|*.dbc;*.db2|所有文件 (*.*)|*.*",
        };
        try
        {
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                dialog.InitialDirectory = dir;
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
                dialog.FileName = Path.GetFileName(path);
        }
        catch
        {
            // 忽略初始目录不可用
        }

        if (dialog.ShowDialog(this) != true)
            return;

        path = dialog.FileName;
        PathBox.Text = path;
        lastRepairNote = null;
        Repaired = false;
        Analyze();
    }

    private void Recheck_Click(object sender, RoutedEventArgs e) => Analyze();

    private void Repair_Click(object sender, RoutedEventArgs e)
    {
        if (report == null || !report.CanFix)
            return;

        var backup = BackupBox.IsChecked == true;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            var outcome = WdbcFormatRepair.Repair(path, backup);
            Mouse.OverrideCursor = null;
            Repaired = true;
            if (!RepairedPaths.Contains(path, StringComparer.OrdinalIgnoreCase))
                RepairedPaths.Add(path);
            RepairSummary = outcome.SummaryText;
            BackupPath = outcome.BackupPath;
            lastRepairNote = $"已修复：{outcome.SummaryText}" +
                             (outcome.BackupPath != null
                                 ? $"；原文件已备份为 {Path.GetFileName(outcome.BackupPath)}"
                                 : "（没有备份）");

            if (openMode)
            {
                Action = FormatDialogAction.RepairedAndOpen;
                DialogResult = true;
                return;
            }

            Analyze();
        }
        catch (Exception ex)
        {
            Mouse.OverrideCursor = null;
            MessageBox.Show(this, "修复失败：" + ex.Message, "修复失败", MessageBoxButton.OK, MessageBoxImage.Error);
            Analyze();
        }
    }

    private void OpenAsIs_Click(object sender, RoutedEventArgs e)
    {
        Action = FormatDialogAction.OpenAsIs;
        DialogResult = true;
    }

    private void Close_Click(object sender, RoutedEventArgs e)
    {
        if (openMode)
        {
            Action = FormatDialogAction.Closed;
            DialogResult = false;
            return;
        }

        Close();
    }
}