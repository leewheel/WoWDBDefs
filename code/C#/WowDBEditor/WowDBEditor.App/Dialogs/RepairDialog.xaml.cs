using System.IO;
using System.Windows;
using System.Windows.Input;
using Microsoft.Win32;
using WowDBEditor.Core;

namespace WowDBEditor.App.Dialogs;

/// <summary>
/// DBC 文件格式修复：扫描目录，列出“数据完好、格式坏了”的文件并修复（只改文件头 / 截掉尾部全零填充）。
/// </summary>
public partial class RepairDialog : Window
{
    private List<WdbcFormatReport> reports = new();

    /// <summary>本次真正修过的文件路径，供主窗口决定是否重新加载当前表。</summary>
    public List<string> FixedPaths { get; } = new();

    public RepairDialog(string startDirectory)
    {
        InitializeComponent();
        DirBox.Text = startDirectory ?? "";
        Loaded += (_, _) => Scan();
    }

    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { Title = "选择要扫描的目录" };
        try
        {
            var initial = DirBox.Text?.Trim();
            if (!string.IsNullOrEmpty(initial) && Directory.Exists(initial))
                dialog.InitialDirectory = Path.GetFullPath(initial);
        }
        catch
        {
            // 记住的目录不可用就不设初始目录
        }

        if (dialog.ShowDialog(this) == true)
        {
            DirBox.Text = dialog.FolderName;
            Scan();
        }
    }

    private void Scan_Click(object sender, RoutedEventArgs e) => Scan();

    private void Scan()
    {
        var dir = DirBox.Text?.Trim();
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
        {
            SummaryText.Text = "目录不存在，请重新选择。";
            return;
        }

        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            reports = WdbcFormatRepair.Scan(dir, RecursiveBox.IsChecked == true);
        }
        catch (Exception ex)
        {
            SummaryText.Text = "扫描失败：" + ex.Message;
            return;
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        RefreshGrid();
    }

    private void RefreshGrid()
    {
        // 只列有问题的（可修 + 无法自动修复）；正常的和跳过的（非 WDBC 等）只在汇总里计数，避免刷屏
        ResultGrid.ItemsSource = reports
            .Where(r => r.Status == WdbcFormatStatus.Repairable || r.Status == WdbcFormatStatus.Unrepairable)
            .ToList();

        var fixable = reports.Count(r => r.Status == WdbcFormatStatus.Repairable);
        var healthy = reports.Count(r => r.Status == WdbcFormatStatus.Healthy);
        var notWdbc = reports.Count(r => r.Status == WdbcFormatStatus.NotWdbc);
        var broken = reports.Count(r => r.Status == WdbcFormatStatus.Unrepairable);
        SummaryText.Text = $"扫描 {reports.Count:N0} 个文件：可修复 {fixable} 个，正常 {healthy:N0} 个，" +
                           $"无法自动修复 {broken} 个，跳过（非 WDBC 等）{notWdbc} 个。" +
                           (fixable > 0 ? "  修复只改文件头 20 字节，数据一个字节都不动。" : "");
        FixAllButton.IsEnabled = fixable > 0;
        FixSelectedButton.IsEnabled = fixable > 0;
    }

    private void FixAll_Click(object sender, RoutedEventArgs e) =>
        FixItems(reports.Where(r => r.Status == WdbcFormatStatus.Repairable).ToList());

    private void FixSelected_Click(object sender, RoutedEventArgs e)
    {
        var selected = ResultGrid.SelectedItems.OfType<WdbcFormatReport>()
            .Where(r => r.Status == WdbcFormatStatus.Repairable)
            .ToList();
        if (selected.Count == 0)
        {
            MessageBox.Show(this, "请先在列表里选中要修复的行（只有“可修复”的才能修）。", "提示",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        FixItems(selected);
    }

    private void FixItems(List<WdbcFormatReport> targets)
    {
        if (targets.Count == 0)
            return;

        var backup = BackupBox.IsChecked == true;
        var done = 0;
        var failures = new List<string>();
        Mouse.OverrideCursor = Cursors.Wait;
        try
        {
            foreach (var report in targets)
            {
                try
                {
                    var outcome = WdbcFormatRepair.Repair(report.Path, backup);
                    if (outcome.Changed)
                    {
                        done++;
                        if (!FixedPaths.Contains(report.Path, StringComparer.OrdinalIgnoreCase))
                            FixedPaths.Add(report.Path);
                    }
                }
                catch (Exception ex)
                {
                    failures.Add($"{report.FileName}：{ex.Message}");
                }
            }
        }
        finally
        {
            Mouse.OverrideCursor = null;
        }

        // 修完重新扫一遍，后面的数字才是真实状态
        Scan();

        var message = $"已修复 {done} 个文件" + (backup ? "（原文件已备份为 .bak）" : "（未备份）") + "。";
        if (failures.Count > 0)
            message += Environment.NewLine + Environment.NewLine + "以下文件没修成：" + Environment.NewLine +
                       string.Join(Environment.NewLine, failures.Take(12));
        MessageBox.Show(this, message, "修复文件格式", MessageBoxButton.OK,
            failures.Count > 0 ? MessageBoxImage.Warning : MessageBoxImage.Information);
    }

    private void Details_Click(object sender, RoutedEventArgs e) => OpenDetails(ResultGrid.SelectedItem as WdbcFormatReport);

    private void ResultGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (ResultGrid.SelectedItem is WdbcFormatReport r)
            OpenDetails(r);
    }

    /// <summary>打开格式诊断窗口看单个文件的表头详情（也可在窗口里直接修复）。</summary>
    private void OpenDetails(WdbcFormatReport report)
    {
        if (report == null)
        {
            MessageBox.Show(this, "请先在列表里选中一个文件。", "提示", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new FormatDiagnoseDialog(report.Path, openMode: false) { Owner = this };
        dialog.ShowDialog();
        if (!dialog.Repaired)
            return;

        foreach (var p in dialog.RepairedPaths)
            if (!FixedPaths.Contains(p, StringComparer.OrdinalIgnoreCase))
                FixedPaths.Add(p);
        Scan();
    }

    private void Close_Click(object sender, RoutedEventArgs e) => Close();
}