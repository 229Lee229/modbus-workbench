using System.Globalization;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Storage;
using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Desktop;

public partial class MainWindow
{
    private bool projectFileBusy;
    private string? projectPath;

    private bool CanSaveProject => !projectFileBusy && !loadingHistory && !changingConnection && !closing;
    private bool CanOpenProject => CanSaveProject && !sending && readRun is null && writeRun is null;
    private static string ProjectFileFilter => T("Modbus project (*.modbus.json)|*.modbus.json|JSON files (*.json)|*.json",
        "Modbus 项目 (*.modbus.json)|*.modbus.json|JSON 文件 (*.json)|*.json");

    private async void SaveProjectClick(object sender, RoutedEventArgs args)
    {
        if (!CanSaveProject)
            return;

        try
        {
            var project = CaptureProject();
            var dialog = new SaveFileDialog
            {
                Filter = ProjectFileFilter,
                DefaultExt = ".modbus.json",
                AddExtension = true,
                FileName = projectPath is null ? "ModbusProject" : Path.GetFileName(projectPath),
                InitialDirectory = Path.GetDirectoryName(projectPath) ?? string.Empty
            };
            if (dialog.ShowDialog(this) != true)
                return;

            projectFileBusy = true;
            UpdateButtons();
            await WorkbenchProjectFile.SaveAsync(dialog.FileName, project, shutdown.Token);
            projectPath = dialog.FileName;
            if (!closing)
                StatusText.Text = T($"Project saved · {projectPath}", $"项目已保存 · {projectPath}");
        }
        catch (Exception exception)
        {
            if (!closing)
                StatusText.Text = T($"Could not save the project. {exception.Message}", $"保存项目失败。{exception.Message}");
        }
        finally
        {
            projectFileBusy = false;
            if (!closing)
                UpdateButtons();
        }
    }

    private async void OpenProjectClick(object sender, RoutedEventArgs args)
    {
        if (!CanOpenProject)
            return;

        var dialog = new OpenFileDialog
        {
            Filter = ProjectFileFilter,
            DefaultExt = ".modbus.json",
            InitialDirectory = Path.GetDirectoryName(projectPath) ?? string.Empty
        };
        if (dialog.ShowDialog(this) != true)
            return;

        projectFileBusy = true;
        WorkbenchContent.IsEnabled = false;
        UpdateButtons();
        try
        {
            var project = await WorkbenchProjectFile.LoadAsync(dialog.FileName, shutdown.Token);
            if (closing || !ConfirmProjectReplacement())
                return;

            await DisposeConnectionsAsync();
            if (closing)
                return;

            ApplyProject(project);
            projectPath = dialog.FileName;
            StatusText.Text = T($"Project opened · {projectPath}. Connect to start polling.",
                $"项目已打开 · {projectPath}。连接设备后可开始轮询。");
        }
        catch (Exception exception)
        {
            if (!closing)
                StatusText.Text = T($"Could not open the project. {exception.Message}", $"打开项目失败。{exception.Message}");
        }
        finally
        {
            projectFileBusy = false;
            if (!closing)
            {
                WorkbenchContent.IsEnabled = true;
                UpdateButtons();
            }
        }
    }

    private bool ConfirmProjectReplacement()
    {
        if (tasks.Count == 0 && points.Count == 0 && !connections.Values.Any(transport => transport.IsConnected))
            return true;

        return MessageBox.Show(this,
            T("Open this project and replace the current tasks and monitor points? Any active connections will be closed.",
                "打开此项目并替换当前的任务和监视点？现有连接将断开。"),
            T("Open Project", "打开项目"), MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    }

    private WorkbenchProject CaptureProject()
    {
        ConnectionSettings current = ReadConnection();
        var names = tasks.Select(task => task.Connection)
            .Concat(points.Select(point => point.Connection))
            .Prepend(current.Name).Distinct(StringComparer.OrdinalIgnoreCase);
        ConnectionSettings[] settings = names.Select(name =>
        {
            if (StringComparer.OrdinalIgnoreCase.Equals(name, current.Name))
                return current;
            if (profiles.TryGetValue(name, out var profile))
                return profile;
            throw new FormatException(T($"Configure the connection named '{name}' before saving.",
                $"请先配置名为“{name}”的连接，再保存项目。"));
        }).ToArray();

        FunctionCode function = (FunctionInput.SelectedItem as FunctionChoice)?.Function
            ?? throw new FormatException(T("Choose a function code.", "请选择功能码。"));
        byte unitId = (byte)ParseNumber(UnitInput.Text, 0, 255, T("Unit ID", "Unit ID / 站号"));
        var request = new ProjectRequestEditor(function, unitId, AddressInput.Text, QuantityInput.Text, ValueInput.Text);

        return new WorkbenchProject(WorkbenchProjectFile.CurrentVersion, current.Name, settings,
            tasks.Select(task => new ProjectTask(task.Connection, task.Request)).ToArray(),
            points.Select(point => new ProjectPoint(point.Connection, point.UnitId, point.Area, point.Address,
                point.Name, point.Type, point.Order)).ToArray(),
            ParseNumber(RoundsInput.Text, 0, 65535, T("Rounds", "轮数")),
            ParseNumber(IntervalInput.Text, 0, 600000, T("Interval", "间隔")), request);
    }

    private void ApplyProject(WorkbenchProject project)
    {
        foreach (var profile in project.Connections)
            Remember(profile);

        ConnectionNameInput.SelectedItem = profileNames.First(name =>
            StringComparer.OrdinalIgnoreCase.Equals(name, project.ActiveConnection));
        ConnectionNameInput.Text = project.ActiveConnection;
        ApplyConnectionSettings(profiles[project.ActiveConnection]);

        tasks.Clear();
        foreach (var task in project.Tasks)
            tasks.Add(new TaskItem(task.Connection, task.Request));

        points.Clear();
        points.AddRange(project.Points.Select(point => new MonitorPoint(point.Connection, point.UnitId, point.Area,
            point.Address, point.Name, point.Type, point.Order)));
        RefreshPoints();

        RoundsInput.Text = project.Rounds.ToString(CultureInfo.InvariantCulture);
        IntervalInput.Text = project.IntervalMs.ToString(CultureInfo.InvariantCulture);
        FunctionInput.SelectedItem = FunctionInput.Items.OfType<FunctionChoice>()
            .First(choice => choice.Function == project.Request.Function);
        UnitInput.Text = project.Request.UnitId.ToString(CultureInfo.InvariantCulture);
        AddressInput.Text = project.Request.Address;
        QuantityInput.Text = project.Request.Quantity;
        ValueInput.Text = project.Request.Values;
    }

    private void RememberDraftConnection()
    {
        try
        {
            Remember(ReadConnection());
        }
        catch (FormatException)
        {
            // Users can draft a task or point before filling in the connection details.
        }
    }

    private Task DisposeConnectionsAsync()
    {
        var transports = connections.Values.ToArray();
        connections.Clear();
        return Task.WhenAll(transports.Select(transport => transport.DisposeAsync().AsTask()));
    }
}
