using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using WowDBEditor.Core;
using WowDBEditor.Core.Diff;

namespace WowDBEditor.App.Dialogs;

public partial class CompareDialog : Window
{
    /// <summary>把「一行里的多处字段差异」摊平成表格行，方便逐条看、逐条筛。</summary>
    public sealed class DiffRowView
    {
        public string KindText { get; init; }
        public string Id { get; init; }
        public int IndexA { get; init; }
        public int IndexB { get; init; }
        public string Column { get; init; }
        public string ValueA { get; init; }
        public string ValueB { get; init; }
        public RowDiffKind Kind { get; init; }

        public override string ToString() =>
            $"{KindText} ID {Id} {Column}: {ValueA} → {ValueB}";
    }

    private readonly DefinitionService definitions;
    private readonly string startDirectory;
    private readonly string currentFile;
    private DiffReport report;
    private List<DiffRowView> rows = new();

    public CompareDialog(DefinitionService definitions, string startDirectory, string currentFile)
    {
        InitializeComponent();
        this.definitions = definitions;
        this.startDirectory = startDirectory;
        this.currentFile = currentFile;

        PathABox.Text = currentFile ?? "";
        if (definitions == null || !Directory.Exists(definitions.DefinitionsDirectory))
            SummaryText.Text = "定义目录不可用，无法比较。请先在「工具 → 设置」里指定 definitions。";
    }

    private void BrowseA_Click(object sender, RoutedEventArgs e) => BrowseInto(PathABox);

    private void BrowseB_Click(object sender, RoutedEventArgs e) => BrowseInto(PathBBox);

    private void BrowseInto(System.Windows.Controls.TextBox box)
    {
        var dialog = new OpenFileDialog
        {
            Title = "选择 DBC/DB2 文件",
            Filter = "DBC/DB2 文件 (*.dbc;*.db2;*.adb;*.wdb)|*.dbc;*.db2;*.adb;*.wdb|所有文件 (*.*)|*.*"
        };

        var initial = Path.GetDirectoryName(box.Text?.Trim() is { Length: > 0 } path && File.Exists(path)
            ? path
            : startDirectory);
        if (SafeDialog.Show(dialog, this, initial))
            box.Text = dialog.FileName;
    }

    private void UseCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(currentFile))
            PathABox.Text = currentFile;
    }

    private void Swap_Click(object sender, RoutedEventArgs e)
    {
        (PathABox.Text, PathBBox.Text) = (PathBBox.Text, PathABox.Text);
    }

    private void Compare_Click(object sender, RoutedEventArgs e)
    {
        var pathA = PathABox.Text?.Trim();
        var pathB = PathBBox.Text?.Trim();

        if (string.IsNullOrEmpty(pathA) || !File.Exists(pathA))
        {
            MessageBox.Show(this, "请先选择 A（基准）文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (string.IsNullOrEmpty(pathB) || !File.Exists(pathB))
        {
            MessageBox.Show(this, "请先选择 B（对比）文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        if (definitions == null)
        {
            MessageBox.Show(this, "尚未配置定义目录，无法比较。请先在「工具 → 设置」里指定 definitions 文件夹。",
                "需要定义目录", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var align = AlignBox.SelectedIndex == 1 ? DiffAlign.ByIndex : DiffAlign.ById;
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            report = TableComparer.Compare(pathA, pathB, definitions, null, null,
                new TableComparer.Options { Align = align });
        }
        catch (Exception ex)
        {
            report = null;
            SummaryText.Text = "比较失败：" + ex.Message;
            StatusText.Text = "";
            ResultGrid.ItemsSource = null;
            ExportButton.IsEnabled = false;
            return;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        BuildRows();
        SummaryText.Text = BuildSummary(report);
        ExportButton.IsEnabled = true;
        StatusText.Text = report.Identical
            ? "两个文件的数据完全一致。"
            : $"共 {report.Rows.Count:N0} 行有差异，{report.CellChangeCount:N0} 处字段变化；可在上方按类型筛选，或导出报告看全部明细。";
    }

    private static string BuildSummary(DiffReport report)
    {
        var sb = new StringBuilder();
        sb.AppendLine(report.Headline);
        sb.AppendLine($"A（基准）：{report.A.Format}    {report.A.Rows:N0} 行 × {report.A.Columns} 列    " +
                      $"记录 {report.A.RecordSize}B" + (report.A.Build is { } b1 ? $"    BUILD {b1}" : ""));
        sb.AppendLine($"B（对比）：{report.B.Format}    {report.B.Rows:N0} 行 × {report.B.Columns} 列    " +
                      $"记录 {report.B.RecordSize}B" + (report.B.Build is { } b2 ? $"    BUILD {b2}" : ""));

        if (report.ColumnsOnlyInA.Count > 0)
            sb.AppendLine("只在 A 里的列：" + string.Join(", ", report.ColumnsOnlyInA));
        if (report.ColumnsOnlyInB.Count > 0)
            sb.AppendLine("只在 B 里的列：" + string.Join(", ", report.ColumnsOnlyInB));
        if (report.ColumnChangeCounts.Count > 0)
            sb.AppendLine("差异最多的列：" + string.Join("，",
                report.ColumnChangeCounts.Take(6).Select(kv => $"{kv.Key}（{kv.Value} 处）")));

        return sb.ToString().TrimEnd();
    }

    private void BuildRows()
    {
        rows = new List<DiffRowView>();
        if (report == null)
            return;

        foreach (var row in report.Rows)
        {
            if (row.Cells.Count == 0)
            {
                rows.Add(new DiffRowView
                {
                    Kind = row.Kind,
                    KindText = row.KindText,
                    Id = row.Id,
                    IndexA = row.IndexA,
                    IndexB = row.IndexB,
                    Column = "(整行)",
                    ValueA = "",
                    ValueB = ""
                });
                continue;
            }

            foreach (var cell in row.Cells)
            {
                rows.Add(new DiffRowView
                {
                    Kind = row.Kind,
                    KindText = row.KindText,
                    Id = row.Id,
                    IndexA = row.IndexA,
                    IndexB = row.IndexB,
                    Column = cell.Column,
                    ValueA = cell.TextA,
                    ValueB = cell.TextB
                });
            }
        }

        ApplyFilter();
    }

    private void Filter_Changed(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (!IsLoaded || report == null)
            return;
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        IEnumerable<DiffRowView> filtered = FilterBox.SelectedIndex switch
        {
            1 => rows.Where(r => r.Kind == RowDiffKind.Modified),
            2 => rows.Where(r => r.Kind == RowDiffKind.Added),
            3 => rows.Where(r => r.Kind == RowDiffKind.Removed),
            _ => rows
        };

        var list = filtered.ToList();
        ResultGrid.ItemsSource = list;
        if (StatusText != null && report != null)
        {
            StatusText.Text = report.Identical
                ? "两个文件的数据完全一致。"
                : $"当前显示 {list.Count:N0} 条 / 共 {rows.Count:N0} 条差异记录；{report.Rows.Count:N0} 行有差异，" +
                  $"{report.CellChangeCount:N0} 处字段变化。";
        }
    }

    private void Export_Click(object sender, RoutedEventArgs e)
    {
        if (report == null)
            return;

        var dialog = new SaveFileDialog
        {
            Title = "导出比较报告",
            Filter = "CSV 文件 (*.csv)|*.csv|文本文件 (*.txt)|*.txt",
            FileName = $"比较_{Path.GetFileNameWithoutExtension(report.A.Path)}_vs_" +
                       $"{Path.GetFileNameWithoutExtension(report.B.Path)}.csv"
        };

        if (!SafeDialog.Show(dialog, this, Path.GetDirectoryName(report.A.Path)))
            return;

        try
        {
            if (dialog.FilterIndex == 2)
            {
                File.WriteAllText(dialog.FileName, report.ToText(5000), new UTF8Encoding(true));
            }
            else
            {
                // 带 BOM，Excel 打开中文不乱码
                File.WriteAllText(dialog.FileName, report.ToCsv(), new UTF8Encoding(true));
            }

            StatusText.Text = "报告已导出：" + dialog.FileName;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, "导出失败：" + ex.Message, "导出报告",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}