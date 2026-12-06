using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Reporting;
using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Desktop;

public partial class MainWindow
{
    private TransactionFilter activeFilter = new();
    private bool selectingFilter;
    private bool exporting;
    private bool clearingTransactions;

    private void InitializeFilters()
    {
        RefreshFilterChoices();
        KindFilterInput.SelectedIndex = 0;
        ScopeInput.SelectedIndex = 0;
        activeFilter = new TransactionFilter(SessionId: workflow.SessionId, BatchNumber: workflow.CurrentBatch);
    }

    private void RefreshFilterChoices()
    {
        int function = FunctionFilterInput.SelectedIndex;
        int result = ResultFilterInput.SelectedIndex;
        FunctionFilterInput.ItemsSource = new[] { new FunctionChoice(null, T("All functions", "全部功能码")) }.Concat(Functions).ToArray();
        ResultFilterInput.ItemsSource = new[] { new ResultChoice(null, T("All results", "全部结果")) }
            .Concat(Enum.GetValues<TransactionStatus>().Select(status => new ResultChoice(status, StatusName(status)))).ToArray();
        FunctionFilterInput.SelectedIndex = Math.Max(function, 0);
        ResultFilterInput.SelectedIndex = Math.Max(result, 0);
    }

    private TransactionFilter ReadFilter(bool failuresOnly)
    {
        byte? unit = string.IsNullOrWhiteSpace(UnitFilterInput.Text) ? null :
            (byte)ParseNumber(UnitFilterInput.Text, 0, 255, T("Unit ID filter", "筛选站号"));
        string target = ConnectionFilterInput.Text.Trim();
        FunctionCode? function = (FunctionFilterInput.SelectedItem as FunctionChoice)?.Function;
        TransactionStatus? status = (ResultFilterInput.SelectedItem as ResultChoice)?.Status;
        TransactionFilter scope = ScopeInput.SelectedIndex switch
        {
            1 => new TransactionFilter(SessionId: workflow.SessionId),
            2 when HistoryInput.SelectedItem is HistoryRow history =>
                new TransactionFilter(SessionId: history.Session, BatchNumber: history.Batch),
            2 => throw new FormatException(T("Select a past batch.", "请选择历史批次。")),
            3 => new TransactionFilter(From: ParseDate(FromInput.Text), To: ParseDate(ToInput.Text)),
            _ => new TransactionFilter(SessionId: workflow.SessionId, BatchNumber: workflow.CurrentBatch)
        };
        var result = scope with
        {
            ConnectionName = target.Length == 0 ? null : target,
            UnitId = unit,
            Function = function,
            IsWrite = KindFilterInput.SelectedIndex switch { 1 => false, 2 => true, _ => null },
            Status = status,
            FailuresOnly = failuresOnly
        };
        result.Validate();
        return result;
    }

    private static DateTimeOffset? ParseDate(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        if (DateTimeOffset.TryParse(text, CultureInfo.CurrentCulture, DateTimeStyles.AssumeLocal, out var parsed))
            return parsed;
        throw new FormatException(T("Enter a valid local date and time, such as 2026-12-05 08:00.", "请输入有效的本地日期和时间，如 2026-12-05 08:00。"));
    }

    private void FilterChanged(object sender, SelectionChangedEventArgs args)
    {
        if (initialized && !selectingFilter && (ScopeInput.SelectedIndex != 2 || HistoryInput.SelectedItem is not null))
            SetFilter();
    }

    private void SetFilter(bool failuresOnly = false)
    {
        try
        {
            activeFilter = ReadFilter(failuresOnly);
            RefreshView();
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
    }

    private void ApplyFilterClick(object sender, RoutedEventArgs args) => SetFilter();

    private void FailuresClick(object sender, RoutedEventArgs args)
    {
        ResultFilterInput.SelectedIndex = 0;
        SetFilter(failuresOnly: true);
    }

    private void ResetStatsClick(object sender, RoutedEventArgs args)
    {
        int currentBatch = workflow.StartBatch();
        selectingFilter = true;
        ScopeInput.SelectedIndex = 0;
        ResultFilterInput.SelectedIndex = 0;
        selectingFilter = false;
        RefreshHistory();
        SetFilter();
        StatusText.Text = T($"Started batch {currentBatch}.", $"已开启第 {currentBatch} 批统计。");
    }

    private void RefreshHistory(bool selectFirstWhenMissing = true)
    {
        var old = HistoryInput.SelectedItem as HistoryRow;
        var choices = journal.GroupBy(record => (record.SessionId, record.BatchNumber))
            .Where(group => group.Key.SessionId != workflow.SessionId || group.Key.BatchNumber != workflow.CurrentBatch)
            .Select(group => new HistoryRow(group.Key.SessionId, group.Key.BatchNumber, group.Min(row => row.StartedAt)))
            .OrderByDescending(row => row.StartedAt).ToArray();

        selectingFilter = true;
        HistoryInput.ItemsSource = choices;
        HistoryInput.SelectedItem = choices.FirstOrDefault(row => old is not null && row.Session == old.Session && row.Batch == old.Batch)
            ?? (selectFirstWhenMissing ? choices.FirstOrDefault() : null);
        selectingFilter = false;
    }

    private void RefreshView(Guid? selectedId = null)
    {
        if (closing)
            return;
        var selected = (Transactions.SelectedItem as TransactionRow)?.Record.Id;
        var matched = journal.Where(activeFilter.Matches).ToArray();
        var rows = matched.OrderByDescending(record => record.StartedAt).Select(record => new TransactionRow(record)).ToArray();
        Transactions.ItemsSource = rows;
        Transactions.SelectedItem = rows.FirstOrDefault(row => row.Record.Id == selectedId)
            ?? rows.FirstOrDefault(row => row.Record.Id == selected);
        ClearTransactionsButton.IsEnabled = !loadingHistory && !clearingTransactions && rows.Length > 0;

        var statistics = TransactionStatistics.Calculate(matched);
        string scope = activeFilter.BatchNumber is int batch ? T($"Batch {batch}", $"批次 {batch}") : T("Current filter", "当前筛选");
        CountersText.Text = T($"{scope}   Completed {statistics.Completed}   Successful {statistics.Successes}   Failed {statistics.Failures}   Failure rate {statistics.FailureRate:P1}   Connection failures {statistics.ConnectionFailures}   Cancelled {statistics.Cancelled}", $"{scope}　已完成 {statistics.Completed}　成功 {statistics.Successes}　失败 {statistics.Failures}　失败率 {statistics.FailureRate:P1}　连接失败 {statistics.ConnectionFailures}　取消 {statistics.Cancelled}");
        var latency = statistics.Latency;
        LatencyText.Text = T($"Successful responses (ms)   Samples {latency.Count}   Min {Time(latency.MinMs)}   Mean {Time(latency.MeanMs)}   Median {Time(latency.MedianMs)}   P95 {Time(latency.P95Ms)}   Max {Time(latency.MaxMs)}", $"成功响应（ms）　样本 {latency.Count}　最短 {Time(latency.MinMs)}　平均 {Time(latency.MeanMs)}　中位 {Time(latency.MedianMs)}　P95 {Time(latency.P95Ms)}　最长 {Time(latency.MaxMs)}");

        static string Time(double? value) => value?.ToString("0.00", CultureInfo.InvariantCulture) ?? "—";
    }

    private async void ClearTransactionsClick(object sender, RoutedEventArgs args)
    {
        if (loadingHistory || clearingTransactions || closing)
            return;

        var ids = Transactions.Items.OfType<TransactionRow>().Select(row => row.Record.Id).ToHashSet();
        if (ids.Count == 0)
            return;

        clearingTransactions = true;
        ClearTransactionsButton.IsEnabled = false;
        try
        {
            if (MessageBox.Show(this, T($"Delete the {ids.Count} transactions currently displayed? Their locally saved history will also be deleted.", $"确定删除点击时显示的 {ids.Count} 笔记录？本机保存的对应历史记录也会删除。"),
                    T("Clear Transaction History", "清除事务记录"), MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
                return;

            await QueueJournalWrite(() => store.DeleteTransactions(ids));
            journal.RemoveAll(record => ids.Contains(record.Id));
            RefreshHistory(selectFirstWhenMissing: ScopeInput.SelectedIndex != 2);
            StatusText.Text = T($"Cleared {ids.Count} transactions.", $"已清除 {ids.Count} 笔事务记录。");
        }
        catch (Exception exception)
        {
            StatusText.Text = T($"Could not clear transaction history. {exception.Message}", $"清除记录失败。{exception.Message}");
        }
        finally
        {
            clearingTransactions = false;
            RefreshView();
        }
    }

    private async void ExportClick(object sender, RoutedEventArgs args)
    {
        if (exporting || loadingHistory)
        {
            StatusText.Text = T("Wait for the current export or history load to finish.", "请等待当前导出或历史载入完成。");
            return;
        }
        try
        {
            exporting = true;
            bool chinese = WorkbenchLanguage.Current.UseChinese;
            string ExportText(string english, string translated) => WorkbenchLanguage.Select(chinese, english, translated);
            ReportOptions options = 0;
            if (ExportSummary.IsChecked == true) options |= ReportOptions.Summary;
            if (ExportLatency.IsChecked == true) options |= ReportOptions.Latency;
            if (ExportFailures.IsChecked == true) options |= ReportOptions.Failures;
            if (ExportJournal.IsChecked == true) options |= ReportOptions.Journal;
            if (ExportPoints.IsChecked == true) options |= ReportOptions.ParsedValues;
            if (ExportRaw.IsChecked == true) options |= ReportOptions.RawFrames;

            var inputs = journal.ToArray();
            TransactionFilter filter = activeFilter;
            var snapshot = await Task.Run(() => ReportSnapshot.Create(inputs, filter));
            var preview = await Task.Run(() => ExcelReportWriter.Preview(snapshot, options, chinese));
            string sheets = string.Join(Environment.NewLine, preview.Select(sheet => ExportText($"{sheet.Name}  {sheet.DataRows} rows", $"{sheet.Name}　{sheet.DataRows} 行")));
            if (MessageBox.Show(this, ExportText($"Matching transactions: {snapshot.Transactions.Count}\n\n{sheets}", $"匹配事务 {snapshot.Transactions.Count} 笔\n\n{sheets}"),
                ExportText("Export Preview", "导出预览"), MessageBoxButton.OKCancel, MessageBoxImage.Information) != MessageBoxResult.OK)
                return;

            var dialog = new SaveFileDialog
            {
                Filter = ExportText("Excel workbook (*.xlsx)|*.xlsx", "Excel 工作簿 (*.xlsx)|*.xlsx"),
                DefaultExt = ".xlsx",
                AddExtension = true,
                FileName = $"Modbus-{DateTime.Now:yyyyMMdd-HHmmss}.xlsx"
            };
            if (dialog.ShowDialog(this) != true)
                return;

            string path = dialog.FileName;
            await Task.Run(() => ExcelReportWriter.Write(path, snapshot, options, chinese: chinese));
            StatusText.Text = T($"Exported · {path}", $"已导出 · {path}");
        }
        catch (Exception exception)
        {
            StatusText.Text = T($"Could not export the report. {exception.Message}", $"报告导出失败。{exception.Message}");
        }
        finally
        {
            exporting = false;
        }
    }

    private sealed record ResultChoice(TransactionStatus? Status, string Title);
    private sealed record HistoryRow(Guid Session, int Batch, DateTimeOffset StartedAt)
    {
        public string Label => $"{StartedAt.ToLocalTime():MM-dd HH:mm} / {Batch}";
    }
}
