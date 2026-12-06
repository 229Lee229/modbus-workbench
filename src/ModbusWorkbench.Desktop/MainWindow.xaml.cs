using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Storage;
using ModbusWorkbench.Infrastructure.Transport;

namespace ModbusWorkbench.Desktop;

public partial class MainWindow : Window
{
    private static readonly FunctionChoice[] Functions =
    [
        new(FunctionCode.ReadCoils, "0x01 读线圈"),
        new(FunctionCode.ReadDiscreteInputs, "0x02 读离散输入"),
        new(FunctionCode.ReadHoldingRegisters, "0x03 读保持寄存器"),
        new(FunctionCode.ReadInputRegisters, "0x04 读输入寄存器"),
        new(FunctionCode.WriteSingleCoil, "0x05 写单线圈"),
        new(FunctionCode.WriteSingleRegister, "0x06 写单寄存器"),
        new(FunctionCode.WriteMultipleCoils, "0x0F 写多线圈"),
        new(FunctionCode.WriteMultipleRegisters, "0x10 写多寄存器")
    ];
    private static readonly string DataDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModbusWorkbench");

    private readonly WorkbenchWorkflow workflow = new();
    private readonly SqliteTransactionStore store = new(Path.Combine(DataDirectory, "transactions.sqlite3"));
    private readonly Dictionary<string, ConnectionSettings> profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, IModbusTransport> connections = new(StringComparer.OrdinalIgnoreCase);
    private readonly ObservableCollection<string> profileNames = [];
    private readonly ObservableCollection<TaskItem> tasks = [];
    private readonly List<MonitorPoint> points = [];
    private readonly List<TransactionRecord> journal = [];
    private readonly CancellationTokenSource shutdown = new();
    private CancellationTokenSource? readRun;
    private CancellationTokenSource? writeRun;
    private bool initialized;
    private bool loadingHistory;
    private bool changingConnection;
    private bool sending;
    private bool closing;
    private Task journalWriteTail = Task.CompletedTask;

    private string ProfileName => ConnectionNameInput.Text.Trim();
    private string ProfilesPath => Path.Combine(DataDirectory, "connections.json");
    private IModbusTransport? CurrentTransport => connections.GetValueOrDefault(ProfileName);

    public MainWindow()
    {
        InitializeComponent();
        ConnectionNameInput.ItemsSource = profileNames;
        ProtocolInput.SelectedIndex = 0;
        ParityInput.ItemsSource = Enum.GetValues<SerialParity>();
        ParityInput.SelectedItem = SerialParity.Even;
        StopInput.ItemsSource = Enum.GetValues<SerialStopBits>();
        StopInput.SelectedItem = SerialStopBits.One;
        FunctionInput.ItemsSource = Functions;
        FunctionInput.SelectedIndex = 2;
        PointAreaInput.ItemsSource = Enum.GetValues<ModbusArea>();
        PointAreaInput.SelectedItem = ModbusArea.HoldingRegisters;
        PointTypeInput.ItemsSource = Enum.GetValues<PointDataType>();
        PointTypeInput.SelectedItem = PointDataType.UInt16;
        WordOrderInput.ItemsSource = Enum.GetValues<WordOrder>();
        WordOrderInput.SelectedItem = WordOrder.HighWordFirst;
        QueuedTasks.ItemsSource = tasks;
        InitializeFilters();
        initialized = true;
        ConnectionNameInput.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateButtons()));
        Loaded += LoadData;
        UpdateButtons();
        RefreshView();
    }

    private async void LoadData(object sender, RoutedEventArgs args)
    {
        Loaded -= LoadData;
        loadingHistory = true;
        try
        {
            string path = ProfilesPath;
            var saved = await Task.Run(() => File.Exists(path)
                ? JsonSerializer.Deserialize<ConnectionSettings[]>(File.ReadAllText(path)) ?? []
                : []);
            foreach (var setting in saved)
                Remember(setting);
            if (profiles.Count > 0)
                ConnectionNameInput.SelectedIndex = 0;
            RefreshPorts();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"连接配置载入失败。{exception.Message}";
        }
        try
        {
            var stored = await Task.Run(() => store.Load(new TransactionFilter()));
            var current = journal.Select(record => record.Id).ToHashSet();
            journal.AddRange(stored.Where(record => !current.Contains(record.Id)));
            RefreshHistory();
        }
        catch (Exception exception)
        {
            StatusText.Text = $"历史记录载入失败。{exception.Message}";
        }
        finally
        {
            loadingHistory = false;
            RefreshView();
        }
    }

    private void Remember(ConnectionSettings setting)
    {
        if (!profiles.ContainsKey(setting.Name))
            profileNames.Add(setting.Name);
        profiles[setting.Name] = setting;
    }

    private void ConnectionChoiceChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!initialized || ConnectionNameInput.SelectedItem is not string name || !profiles.TryGetValue(name, out var profile))
            return;

        ProtocolInput.SelectedIndex = profile.Protocol == ProtocolKind.Tcp ? 0 : 1;
        HostInput.Text = profile.Host;
        PortInput.Text = profile.Port.ToString(CultureInfo.InvariantCulture);
        SerialInput.Text = profile.SerialPortName;
        BaudInput.Text = profile.BaudRate.ToString(CultureInfo.InvariantCulture);
        ParityInput.SelectedItem = profile.Parity;
        StopInput.SelectedItem = profile.StopBits;
        TimeoutInput.Text = profile.TimeoutMs.ToString(CultureInfo.InvariantCulture);
        UpdateButtons();
        StatusText.Text = connections.GetValueOrDefault(name)?.IsConnected == true ? $"已连接 · {name}" : $"未连接 · {name}";
    }

    private void ProtocolChanged(object sender, SelectionChangedEventArgs args)
    {
        if (TcpEditor is null || RtuEditor is null)
            return;
        bool serial = ProtocolInput.SelectedIndex == 1;
        TcpEditor.Visibility = serial ? Visibility.Collapsed : Visibility.Visible;
        RtuEditor.Visibility = serial ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RefreshPortsClick(object sender, RoutedEventArgs args)
    {
        try { RefreshPorts(); }
        catch (Exception exception) { StatusText.Text = exception.Message; }
    }

    private void RefreshPorts()
    {
        string selected = SerialInput.Text;
        var ports = SerialPort.GetPortNames().Order(StringComparer.OrdinalIgnoreCase).ToArray();
        SerialInput.ItemsSource = ports;
        SerialInput.Text = selected.Length == 0 ? ports.FirstOrDefault() ?? string.Empty : selected;
    }

    private ConnectionSettings ReadConnection()
    {
        string name = ProfileName;
        if (string.IsNullOrWhiteSpace(name))
            throw new FormatException("请输入连接名称。");

        int timeout = ParseNumber(TimeoutInput.Text, 10, 60000, "响应超时");
        if (ProtocolInput.SelectedIndex == 1)
        {
            string port = SerialInput.Text.Trim();
            if (port.Length == 0)
                throw new FormatException("请选择或输入串口。");

            return new ConnectionSettings(name, ProtocolKind.Rtu, SerialPortName: port,
                BaudRate: ParseNumber(BaudInput.Text, 1, 2000000, "波特率"),
                Parity: (SerialParity)(ParityInput.SelectedItem ?? SerialParity.Even),
                StopBits: (SerialStopBits)(StopInput.SelectedItem ?? SerialStopBits.One), TimeoutMs: timeout);
        }

        string host = HostInput.Text.Trim();
        if (host.Length == 0)
            throw new FormatException("请输入主机名或 IP 地址。");

        return new ConnectionSettings(name, ProtocolKind.Tcp, Host: host,
            Port: ParseNumber(PortInput.Text, 1, 65535, "端口"), TimeoutMs: timeout);
    }

    private async void ConnectClick(object sender, RoutedEventArgs args)
    {
        ConnectionSettings? config = null;
        try
        {
            changingConnection = true;
            UpdateButtons();
            config = ReadConnection();
            if (connections.Remove(config.Name, out var old))
                await old.DisposeAsync();

            IModbusTransport transport = config.Protocol == ProtocolKind.Tcp
                ? new TcpModbusTransport(config) : new RtuModbusTransport(config);
            try
            {
                StatusText.Text = $"正在连接 · {config.Name}";
                await transport.ConnectAsync(shutdown.Token);
                connections.Add(config.Name, transport);
            }
            catch
            {
                await transport.DisposeAsync();
                throw;
            }

            Remember(config);
            StatusText.Text = $"已连接 · {config.Name}";
            try
            {
                Directory.CreateDirectory(DataDirectory);
                string path = ProfilesPath;
                var snapshot = profiles.Values.ToArray();
                await Task.Run(() => File.WriteAllText(path, JsonSerializer.Serialize(snapshot)));
            }
            catch (Exception exception)
            {
                StatusText.Text = $"已连接，配置保存失败。{exception.Message}";
            }
        }
        catch (Exception exception)
        {
            StatusText.Text = $"连接失败。{exception.Message}";
            if (config is not null)
                await PublishAsync(new TransactionRecord(Guid.NewGuid(), workflow.SessionId, workflow.CurrentBatch,
                    config, null, DateTimeOffset.UtcNow, new ExchangeResult(TransactionStatus.ConnectionFailed, [], [],
                        TimeSpan.Zero, Detail: exception.Message), Attempts: 0));
        }
        finally
        {
            changingConnection = false;
            UpdateButtons();
        }
    }

    private async void DisconnectClick(object sender, RoutedEventArgs args)
    {
        if (CurrentTransport is not { } transport)
            return;
        try
        {
            changingConnection = true;
            UpdateButtons();
            StopRuns();
            await transport.DisconnectAsync();
            StatusText.Text = $"已断开 · {transport.Settings.Name}";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"断开失败。{exception.Message}";
        }
        finally
        {
            changingConnection = false;
            UpdateButtons();
        }
    }

    private void UpdateButtons()
    {
        if (!initialized)
            return;
        bool connected = CurrentTransport?.IsConnected == true;
        ConnectButton.IsEnabled = !changingConnection && !connected;
        DisconnectButton.IsEnabled = !changingConnection && connected;
        SendButton.IsEnabled = !changingConnection && !sending && connected;
    }

    private void FunctionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (QuantityEditor is null || ValueEditor is null)
            return;
        bool write = FunctionInput.SelectedItem is FunctionChoice { Function: { } code } && !ModbusCodec.IsRead(code);
        QuantityEditor.Visibility = write ? Visibility.Collapsed : Visibility.Visible;
        ValueEditor.Visibility = write ? Visibility.Visible : Visibility.Collapsed;
    }

    private ModbusRequest BuildRequest()
    {
        FunctionCode code = (FunctionInput.SelectedItem as FunctionChoice)?.Function
            ?? throw new FormatException("请选择功能码。");
        byte unit = (byte)ParseNumber(UnitInput.Text, 0, 255, "Unit ID / 站号");
        ushort address = ModbusPoints.ParseAddress(AddressInput.Text);
        var request = ModbusCodec.IsRead(code)
            ? new ModbusRequest(unit, code, address, ModbusPoints.ParseAddress(QuantityInput.Text))
            : BuildWrite();

        ModbusCodec.ValidateRequest(request);
        return request;

        ModbusRequest BuildWrite()
        {
            ushort[] values = ValueInput.Text.Split(
                [',', '，', ';', '；', ' ', '\t', '\r', '\n'],
                StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(ModbusPoints.ParseAddress).ToArray();
            return new ModbusRequest(unit, code, address, checked((ushort)values.Length), values);
        }
    }

    private async void SendClick(object sender, RoutedEventArgs args)
    {
        if (CurrentTransport is not { IsConnected: true } transport)
            return;
        try
        {
            sending = true;
            UpdateButtons();
            var request = BuildRequest();
            ValidateProtocol(transport, request);
            if (request.IsWrite && !ConfirmWrites([new WorkbenchStep(transport, request)], 1))
                return;

            StatusText.Text = $"正在等待应答 · {transport.Settings.Name}";
            var record = await workflow.IssueAsync(transport, request, points.ToArray(), shutdown: shutdown.Token);
            await PublishAsync(record);
            StatusText.Text = record.Result.Detail is null
                ? StatusName(record.Result.Status) : $"{StatusName(record.Result.Status)}。{record.Result.Detail}";
            if (transport.Settings.Protocol == ProtocolKind.Tcp && !transport.IsConnected)
                StatusText.Text += " 请重新连接。";
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
        finally
        {
            sending = false;
            UpdateButtons();
        }
    }

    private void QueueClick(object sender, RoutedEventArgs args)
    {
        try
        {
            string name = ProfileName;
            if (name.Length == 0)
                throw new FormatException("请输入任务所属的连接名称。");
            var request = BuildRequest();
            tasks.Add(new TaskItem(name, request));
            StatusText.Text = $"已加入任务 · {name} / {request.Address}";
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
    }

    private void RemoveTaskClick(object sender, RoutedEventArgs args)
    {
        if (QueuedTasks.SelectedItem is TaskItem task)
            tasks.Remove(task);
    }

    private async void RunReadsClick(object sender, RoutedEventArgs args) => await RunTasksAsync(false);
    private async void RunWritesClick(object sender, RoutedEventArgs args) => await RunTasksAsync(true);
    private void StopTasksClick(object sender, RoutedEventArgs args)
    {
        StopRuns();
        StatusText.Text = "已请求停止。已发送的事务会继续收取结果。";
    }

    private void StopRuns()
    {
        readRun?.Cancel();
        writeRun?.Cancel();
    }

    private async Task RunTasksAsync(bool write)
    {
        if ((write ? writeRun : readRun) is not null)
            return;

        using var stop = new CancellationTokenSource();
        try
        {
            if (write) writeRun = stop;
            else readRun = stop;

            var steps = tasks.Where(task => task.Request.IsWrite == write).Select(task =>
            {
                if (!connections.TryGetValue(task.Connection, out var transport) || !transport.IsConnected)
                    throw new InvalidOperationException($"请先连接 {task.Connection}。");
                ValidateProtocol(transport, task.Request);
                return new WorkbenchStep(transport, task.Request);
            }).ToArray();
            int rounds = ParseNumber(RoundsInput.Text, write ? 1 : 0, 65535, "轮数");
            int interval = ParseNumber(IntervalInput.Text, 0, 600000, "间隔");
            if (steps.Length == 0)
                throw new InvalidOperationException("请先添加对应的读写任务。");

            if (write && !ConfirmWrites(steps, rounds))
                return;
            StatusText.Text = write ? "正在执行连写" : "正在执行读任务";
            var interruption = await workflow.RunAsync(steps, points.ToArray(), rounds, TimeSpan.FromMilliseconds(interval),
                PublishAsync, stop.Token, shutdown.Token);
            if (stop.IsCancellationRequested)
                StatusText.Text = "任务已停止";
            else if (interruption is not null)
                StatusText.Text = $"TCP 连接已断开 · {interruption.Connection.Name}。任务已停止，请重新连接。{interruption.Result.Detail}";
            else
                StatusText.Text = "任务执行完毕";
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
        finally
        {
            if (write) writeRun = null;
            else readRun = null;
            UpdateButtons();
        }
    }

    private static void ValidateProtocol(IModbusTransport transport, ModbusRequest request)
    {
        if (transport.Settings.Protocol == ProtocolKind.Rtu && request.UnitId is 0 or > 247)
            throw new FormatException("RTU 单播站号须为 1–247。");
    }

    private bool ConfirmWrites(IReadOnlyList<WorkbenchStep> steps, int rounds)
    {
        var lines = steps.Select(step =>
        {
            var setup = step.Transport.Settings;
            string target = setup.Protocol == ProtocolKind.Tcp ? $"{setup.Host}:{setup.Port}" : setup.SerialPortName;
            var request = step.Request;
            return $"{setup.Name} ({target})　站号 {request.UnitId}　0x{(byte)request.Function:X2}　地址 {request.Address}　值 {string.Join(", ", request.Values!)}";
        });
        return MessageBox.Show(this, $"执行 {rounds} 轮\n{string.Join(Environment.NewLine, lines)}", "确认写入",
            MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
    }

    private void AddPointClick(object sender, RoutedEventArgs args)
    {
        try
        {
            string connection = ProfileName;
            if (connection.Length == 0)
                throw new FormatException("请输入点位所属的连接名称。");
            var area = (ModbusArea)(PointAreaInput.SelectedItem ?? ModbusArea.HoldingRegisters);
            var type = (PointDataType)(PointTypeInput.SelectedItem ?? PointDataType.UInt16);
            var order = WordOrderInput.SelectedItem is WordOrder selectedOrder ? selectedOrder : WordOrder.HighWordFirst;
            bool bitArea = area is ModbusArea.Coils or ModbusArea.DiscreteInputs;
            if (bitArea != (type == PointDataType.Bit))
                throw new FormatException("线圈与离散输入使用 Bit，寄存器使用整数或浮点类型。");
            ushort address = ModbusPoints.ParseAddress(PointAddressInput.Text);
            if (address + ModbusPoints.WordCount(type) > 65536)
                throw new FormatException("点位范围超出线上地址上限。");
            byte unit = (byte)ParseNumber(UnitInput.Text, 0, 255, "Unit ID / 站号");
            string name = PointNameInput.Text.Trim();
            points.RemoveAll(point => StringComparer.OrdinalIgnoreCase.Equals(point.Connection, connection) &&
                point.UnitId == unit && point.Area == area && point.Address == address);
            points.Add(new MonitorPoint(connection, unit, area, address, name.Length == 0 ? $"地址 {address}" : name, type, order));
            RefreshPoints();
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
    }

    private void RemovePointClick(object sender, RoutedEventArgs args)
    {
        if (PointGrid.SelectedItem is PointRow row)
        {
            points.Remove(row.Point);
            RefreshPoints();
        }
    }

    private void RefreshPoints() => PointGrid.ItemsSource = points.Select(point => new PointRow(point)).ToArray();

    private Task QueueJournalWrite(Action operation)
    {
        // Queue on the UI thread so a clear runs after writes for records already shown.
        journalWriteTail = journalWriteTail.ContinueWith(_ => operation(),
            CancellationToken.None, TaskContinuationOptions.None, TaskScheduler.Default);
        return journalWriteTail;
    }

    private async Task PublishAsync(TransactionRecord record)
    {
        Task persistence = QueueJournalWrite(() => store.Append(record));
        journal.Add(record);
        if (record.BatchNumber != workflow.CurrentBatch)
            RefreshHistory();
        RefreshView(record.Id);
        RefreshPoints();
        UpdateButtons();
        try
        {
            await persistence;
        }
        catch (Exception exception)
        {
            StatusText.Text = $"事务已保留在当前会话，写入 SQLite 失败。{exception.Message}";
        }
    }

    private void TransactionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Transactions.SelectedItem is not TransactionRow row)
        {
            PacketTree.ItemsSource = null;
            RawFrames.Text = string.Empty;
            return;
        }

        PacketTree.ItemsSource = TransactionDetails.Build(row.Record);
        RawFrames.Text = $"TX  {Hex(row.Record.Result.Tx)}{Environment.NewLine}{Environment.NewLine}RX  {Hex(row.Record.Result.Rx)}";
    }

    protected override async void OnClosed(EventArgs args)
    {
        base.OnClosed(args);
        closing = true;
        StopRuns();
        shutdown.Cancel();
        foreach (var transport in connections.Values.ToArray())
            await transport.DisposeAsync();
        shutdown.Dispose();
    }

    private static string Hex(byte[] bytes) => bytes.Length == 0 ? "—" : BitConverter.ToString(bytes).Replace('-', ' ');

    private static int ParseNumber(string text, int min, int max, string name)
    {
        string trimmed = text.Trim();
        bool hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        string digits = hex ? trimmed[2..] : trimmed;
        if (!int.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw new FormatException($"{name}须在 {min}–{max} 范围内。");
        return value;
    }

    private static string StatusName(TransactionStatus status) => status switch
    {
        TransactionStatus.Success => "成功",
        TransactionStatus.Timeout => "超时",
        TransactionStatus.DeviceException => "设备异常",
        TransactionStatus.FrameError => "报文错误",
        TransactionStatus.TransportError => "传输错误",
        TransactionStatus.Cancelled => "取消",
        _ => "连接失败"
    };

    private sealed record FunctionChoice(FunctionCode? Function, string Title);
    private sealed record TaskItem(string Connection, ModbusRequest Request)
    {
        public string Function => $"0x{(byte)Request.Function:X2}";
        public string Values => Request.Values is { } written ? string.Join(", ", written) : "—";
    }

    private sealed class PointRow(MonitorPoint point)
    {
        public MonitorPoint Point { get; } = point;
        public string Connection => Point.Connection;
        public byte UnitId => Point.UnitId;
        public ushort Address => Point.Address;
        public string Name => Point.Name;
        public string Type => Point.Type.ToString();
        public string Raw => Point.LastValue is { } value ? string.Join(" ", value.RawWords.Select(word => $"0x{word:X4}")) : "—";
        public string Value => Point.LastValue?.Value ?? "—";
        public string Updated => Point.Updated?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
        public string Status => Point.Status is { } status ? StatusName(status) : "未读取";
    }

    private sealed record TransactionRow(TransactionRecord Record)
    {
        public string Time => Record.StartedAt.ToLocalTime().ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        public byte? Unit => Record.Request?.UnitId;
        public string Function => Record.Request is { } request ? $"0x{(byte)request.Function:X2}" : "—";
        public ushort? Address => Record.Request?.Address;
        public ushort? Quantity => Record.Request?.Quantity;
        public string Elapsed => Record.Result.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture);
        public string Status => StatusName(Record.Result.Status);
    }
}
