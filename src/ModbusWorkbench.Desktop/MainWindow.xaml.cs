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
using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Desktop;

public partial class MainWindow : Window
{
    private static FunctionChoice[] Functions =>
    [
        new(FunctionCode.ReadCoils, T("0x01 Read Coils", "0x01 读线圈")),
        new(FunctionCode.ReadDiscreteInputs, T("0x02 Read Discrete Inputs", "0x02 读离散输入")),
        new(FunctionCode.ReadHoldingRegisters, T("0x03 Read Holding Registers", "0x03 读保持寄存器")),
        new(FunctionCode.ReadInputRegisters, T("0x04 Read Input Registers", "0x04 读输入寄存器")),
        new(FunctionCode.WriteSingleCoil, T("0x05 Write Single Coil", "0x05 写单线圈")),
        new(FunctionCode.WriteSingleRegister, T("0x06 Write Single Register", "0x06 写单寄存器")),
        new(FunctionCode.WriteMultipleCoils, T("0x0F Write Multiple Coils", "0x0F 写多线圈")),
        new(FunctionCode.WriteMultipleRegisters, T("0x10 Write Multiple Registers", "0x10 写多寄存器"))
    ];
    private static readonly string DataDirectory =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ModbusWorkbench");

    private readonly WorkbenchWorkflow workflow = new();
    private readonly SqliteTransactionStore store = new(Path.Combine(DataDirectory, "transactions.sqlite3"));
    private readonly Dictionary<string, ConnectionSettings> profiles = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ConnectionSettings> savedProfiles = new(StringComparer.OrdinalIgnoreCase);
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
        WorkbenchLanguage.Current.UseChinese = ReadPreferredLanguage();
        InitializeComponent();
        LanguageInput.SelectedIndex = WorkbenchLanguage.Current.UseChinese ? 1 : 0;
        ConnectionNameInput.ItemsSource = profileNames;
        ConnectionNameInput.Text = T("Local TCP", "本机 TCP");
        ProtocolInput.SelectedIndex = 0;
        RefreshLanguageChoices();
        PointTypeInput.ItemsSource = Enum.GetValues<PointDataType>();
        PointTypeInput.SelectedItem = PointDataType.UInt16;
        QueuedTasks.ItemsSource = tasks;
        InitializeFilters();
        initialized = true;
        ConnectionNameInput.AddHandler(TextBox.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateButtons()));
        Loaded += LoadData;
        UpdateButtons();
        RefreshView();
    }

    private static string LanguagePath => Path.Combine(DataDirectory, "language.txt");

    private static bool ReadPreferredLanguage()
    {
        try
        {
            return File.Exists(LanguagePath) && File.ReadAllText(LanguagePath).Trim() == "zh-CN";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private void LanguageChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!initialized || LanguageInput.SelectedIndex < 0)
            return;

        bool chinese = LanguageInput.SelectedIndex == 1;
        WorkbenchLanguage.Current.UseChinese = chinese;
        RefreshLanguageChoices();
        RefreshFilterChoices();
        RefreshPoints();
        RefreshView();

        string name = ProfileName;
        StatusText.Text = CurrentTransport?.IsConnected == true
            ? T($"Connected · {name}", $"已连接 · {name}")
            : T("Disconnected", "未连接");

        try
        {
            Directory.CreateDirectory(DataDirectory);
            File.WriteAllText(LanguagePath, chinese ? "zh-CN" : "en");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            StatusText.Text = T($"Could not save the language preference. {exception.Message}",
                $"无法保存语言偏好。{exception.Message}");
        }
    }

    private void RefreshLanguageChoices()
    {
        int selectedFunction = FunctionInput.SelectedIndex;
        FunctionInput.ItemsSource = Functions;
        FunctionInput.SelectedIndex = selectedFunction >= 0 ? selectedFunction : 2;

        SetEnumChoices(ParityInput, SerialParity.Even, parity => parity switch
        {
            SerialParity.None => T("None", "无校验"),
            SerialParity.Odd => T("Odd", "奇校验"),
            SerialParity.Even => T("Even", "偶校验"),
            SerialParity.Mark => T("Mark", "标记"),
            SerialParity.Space => T("Space", "空格"),
            _ => parity.ToString()
        });
        SetEnumChoices(StopInput, SerialStopBits.One, bits => bits switch
        {
            SerialStopBits.One => "1",
            SerialStopBits.OnePointFive => "1.5",
            SerialStopBits.Two => "2",
            _ => bits.ToString()
        });
        SetEnumChoices(PointAreaInput, ModbusArea.HoldingRegisters, area => area switch
        {
            ModbusArea.Coils => T("Coils", "线圈"),
            ModbusArea.DiscreteInputs => T("Discrete inputs", "离散输入"),
            ModbusArea.HoldingRegisters => T("Holding registers", "保持寄存器"),
            ModbusArea.InputRegisters => T("Input registers", "输入寄存器"),
            _ => area.ToString()
        });
        SetEnumChoices(WordOrderInput, WordOrder.HighWordFirst, order => order switch
        {
            WordOrder.HighWordFirst => T("High word first", "高字在前"),
            WordOrder.LowWordFirst => T("Low word first", "低字在前"),
            _ => order.ToString()
        });
    }

    private static void SetEnumChoices<TValue>(ComboBox control, TValue defaultValue, Func<TValue, string> label)
        where TValue : struct, Enum
    {
        var selected = control.SelectedValue is TValue value ? value : defaultValue;
        control.ItemsSource = Enum.GetValues<TValue>().Select(item => new EnumChoice<TValue>(item, label(item))).ToArray();
        control.SelectedValue = selected;
    }

    private sealed record EnumChoice<TValue>(TValue Value, string Label);

    private async void LoadData(object sender, RoutedEventArgs args)
    {
        Loaded -= LoadData;
        loadingHistory = true;
        UpdateButtons();
        try
        {
            string path = ProfilesPath;
            var saved = await Task.Run(() => File.Exists(path)
                ? JsonSerializer.Deserialize<ConnectionSettings[]>(File.ReadAllText(path)) ?? []
                : []);
            foreach (var setting in saved)
            {
                savedProfiles[setting.Name] = setting;
                Remember(setting);
            }
            if (profiles.Count > 0)
                ConnectionNameInput.SelectedIndex = 0;
            RefreshPorts();
        }
        catch (Exception exception)
        {
            StatusText.Text = T($"Could not load connection profiles. {exception.Message}", $"连接配置载入失败。{exception.Message}");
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
            StatusText.Text = T($"Could not load transaction history. {exception.Message}", $"历史记录载入失败。{exception.Message}");
        }
        finally
        {
            loadingHistory = false;
            UpdateButtons();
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

        ApplyConnectionSettings(profile);
        UpdateButtons();
        StatusText.Text = connections.GetValueOrDefault(name)?.IsConnected == true ? T($"Connected · {name}", $"已连接 · {name}") : T($"Disconnected · {name}", $"未连接 · {name}");
    }

    private void ApplyConnectionSettings(ConnectionSettings profile)
    {
        ProtocolInput.SelectedIndex = profile.Protocol == ProtocolKind.Tcp ? 0 : 1;
        HostInput.Text = profile.Host;
        PortInput.Text = profile.Port.ToString(CultureInfo.InvariantCulture);
        SerialInput.Text = profile.SerialPortName;
        BaudInput.Text = profile.BaudRate.ToString(CultureInfo.InvariantCulture);
        ParityInput.SelectedValue = profile.Parity;
        StopInput.SelectedValue = profile.StopBits;
        TimeoutInput.Text = profile.TimeoutMs.ToString(CultureInfo.InvariantCulture);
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
            throw new FormatException(T("Enter a connection name.", "请输入连接名称。"));

        int timeout = ParseNumber(TimeoutInput.Text, 10, 60000, T("Response timeout", "响应超时"));
        if (ProtocolInput.SelectedIndex == 1)
        {
            string port = SerialInput.Text.Trim();
            if (port.Length == 0)
                throw new FormatException(T("Select or enter a serial port.", "请选择或输入串口。"));

            return new ConnectionSettings(name, ProtocolKind.Rtu, SerialPortName: port,
                BaudRate: ParseNumber(BaudInput.Text, 1, 2000000, T("Baud rate", "波特率")),
                Parity: (SerialParity)(ParityInput.SelectedValue ?? SerialParity.Even),
                StopBits: (SerialStopBits)(StopInput.SelectedValue ?? SerialStopBits.One), TimeoutMs: timeout);
        }

        string host = HostInput.Text.Trim();
        if (host.Length == 0)
            throw new FormatException(T("Enter a hostname or IP address.", "请输入主机名或 IP 地址。"));

        return new ConnectionSettings(name, ProtocolKind.Tcp, Host: host,
            Port: ParseNumber(PortInput.Text, 1, 65535, T("Port", "端口")), TimeoutMs: timeout);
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
                StatusText.Text = T($"Connecting · {config.Name}", $"正在连接 · {config.Name}");
                await transport.ConnectAsync(shutdown.Token);
                connections.Add(config.Name, transport);
            }
            catch
            {
                await transport.DisposeAsync();
                throw;
            }

            Remember(config);
            StatusText.Text = T($"Connected · {config.Name}", $"已连接 · {config.Name}");
            try
            {
                Directory.CreateDirectory(DataDirectory);
                string path = ProfilesPath;
                savedProfiles[config.Name] = config;
                var snapshot = savedProfiles.Values.ToArray();
                await Task.Run(() => File.WriteAllText(path, JsonSerializer.Serialize(snapshot)));
            }
            catch (Exception exception)
            {
                StatusText.Text = T($"Connected, but the profile could not be saved. {exception.Message}", $"已连接，配置保存失败。{exception.Message}");
            }
        }
        catch (Exception exception)
        {
            StatusText.Text = T($"Connection failed. {exception.Message}", $"连接失败。{exception.Message}");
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
            StatusText.Text = T($"Disconnected · {transport.Settings.Name}", $"已断开 · {transport.Settings.Name}");
        }
        catch (Exception exception)
        {
            StatusText.Text = T($"Could not disconnect. {exception.Message}", $"断开失败。{exception.Message}");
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
        OpenProjectButton.IsEnabled = CanOpenProject;
        SaveProjectButton.IsEnabled = CanSaveProject;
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
            ?? throw new FormatException(T("Choose a function code.", "请选择功能码。"));
        byte unit = (byte)ParseNumber(UnitInput.Text, 0, 255, T("Unit ID", "Unit ID / 站号"));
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

            StatusText.Text = T($"Waiting for response · {transport.Settings.Name}", $"正在等待应答 · {transport.Settings.Name}");
            var record = await workflow.IssueAsync(transport, request, points.ToArray(), shutdown: shutdown.Token);
            await PublishAsync(record);
            StatusText.Text = record.Result.Detail is null
                ? StatusName(record.Result.Status) : $"{StatusName(record.Result.Status)}{T(". ", "。")}{record.Result.Detail}";
            if (transport.Settings.Protocol == ProtocolKind.Tcp && !transport.IsConnected)
                StatusText.Text += T(" Please reconnect.", " 请重新连接。");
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
                throw new FormatException(T("Enter a connection name for this task.", "请输入任务所属的连接名称。"));
            var request = BuildRequest();
            RememberDraftConnection();
            tasks.Add(new TaskItem(name, request));
            StatusText.Text = T($"Task queued · {name} / {request.Address}", $"已加入任务 · {name} / {request.Address}");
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
        StatusText.Text = T("Stop requested. Requests already sent will complete.", "已请求停止。已发送的事务会继续收取结果。");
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
            UpdateButtons();

            var steps = tasks.Where(task => task.Request.IsWrite == write).Select(task =>
            {
                if (!connections.TryGetValue(task.Connection, out var transport) || !transport.IsConnected)
                    throw new InvalidOperationException(T($"Connect to {task.Connection} first.", $"请先连接 {task.Connection}。"));
                ValidateProtocol(transport, task.Request);
                return new WorkbenchStep(transport, task.Request);
            }).ToArray();
            int rounds = ParseNumber(RoundsInput.Text, write ? 1 : 0, 65535, T("Rounds", "轮数"));
            int interval = ParseNumber(IntervalInput.Text, 0, 600000, T("Interval", "间隔"));
            if (steps.Length == 0)
                throw new InvalidOperationException(T("Add a corresponding read or write task first.", "请先添加对应的读写任务。"));

            if (write && !ConfirmWrites(steps, rounds))
                return;
            StatusText.Text = write ? T("Running write sequence", "正在执行连写") : T("Running read tasks", "正在执行读任务");
            var interruption = await workflow.RunAsync(steps, points.ToArray(), rounds, TimeSpan.FromMilliseconds(interval),
                PublishAsync, stop.Token, shutdown.Token);
            if (stop.IsCancellationRequested)
                StatusText.Text = T("Tasks stopped", "任务已停止");
            else if (interruption is not null)
                StatusText.Text = T($"TCP connection lost · {interruption.Connection.Name}. Tasks stopped. Reconnect to continue. {interruption.Result.Detail}", $"TCP 连接已断开 · {interruption.Connection.Name}。任务已停止，请重新连接。{interruption.Result.Detail}");
            else
                StatusText.Text = T("Tasks complete", "任务执行完毕");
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
            throw new FormatException(T("RTU unicast requires Unit ID 1–247.", "RTU 单播站号须为 1–247。"));
    }

    private bool ConfirmWrites(IReadOnlyList<WorkbenchStep> steps, int rounds)
    {
        var lines = steps.Select(step =>
        {
            var setup = step.Transport.Settings;
            string target = setup.Protocol == ProtocolKind.Tcp ? $"{setup.Host}:{setup.Port}" : setup.SerialPortName;
            var request = step.Request;
            return T($"{setup.Name} ({target}) · Unit ID {request.UnitId} · 0x{(byte)request.Function:X2} · Address {request.Address} · Values {string.Join(", ", request.Values!)}", $"{setup.Name} ({target})　站号 {request.UnitId}　0x{(byte)request.Function:X2}　地址 {request.Address}　值 {string.Join(", ", request.Values!)}");
        });
        return MessageBox.Show(this, T($"Run {rounds} round(s)\n{string.Join(Environment.NewLine, lines)}", $"执行 {rounds} 轮\n{string.Join(Environment.NewLine, lines)}"), T("Confirm writes", "确认写入"),
            MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
    }

    private void AddPointClick(object sender, RoutedEventArgs args)
    {
        try
        {
            string connection = ProfileName;
            if (connection.Length == 0)
                throw new FormatException(T("Enter a connection name for this point.", "请输入点位所属的连接名称。"));
            var area = (ModbusArea)(PointAreaInput.SelectedValue ?? ModbusArea.HoldingRegisters);
            var type = (PointDataType)(PointTypeInput.SelectedItem ?? PointDataType.UInt16);
            var order = WordOrderInput.SelectedValue is WordOrder selectedOrder ? selectedOrder : WordOrder.HighWordFirst;
            bool bitArea = area is ModbusArea.Coils or ModbusArea.DiscreteInputs;
            if (bitArea != (type == PointDataType.Bit))
                throw new FormatException(T("Coils and discrete inputs require Bit. Registers require an integer or floating-point type.", "线圈与离散输入使用 Bit，寄存器使用整数或浮点类型。"));
            ushort address = ModbusPoints.ParseAddress(PointAddressInput.Text);
            if (address + ModbusPoints.WordCount(type) > 65536)
                throw new FormatException(T("The point exceeds the protocol address range.", "点位范围超出线上地址上限。"));
            byte unit = (byte)ParseNumber(UnitInput.Text, 0, 255, T("Unit ID", "Unit ID / 站号"));
            string name = PointNameInput.Text.Trim();
            RememberDraftConnection();
            points.RemoveAll(point => StringComparer.OrdinalIgnoreCase.Equals(point.Connection, connection) &&
                point.UnitId == unit && point.Area == area && point.Address == address);
            points.Add(new MonitorPoint(connection, unit, area, address, name, type, order));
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
            StatusText.Text = T($"Transaction retained in this session. Could not save it to SQLite. {exception.Message}", $"事务已保留在当前会话，写入 SQLite 失败。{exception.Message}");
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
        try
        {
            await DisposeConnectionsAsync();
        }
        finally
        {
            shutdown.Dispose();
        }
    }

    private static string Hex(byte[] bytes) => bytes.Length == 0 ? "—" : BitConverter.ToString(bytes).Replace('-', ' ');

    private static int ParseNumber(string text, int min, int max, string name)
    {
        string trimmed = text.Trim();
        bool hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        string digits = hex ? trimmed[2..] : trimmed;
        if (!int.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out int value) || value < min || value > max)
            throw new FormatException(T($"{name} must be between {min} and {max}.", $"{name}须在 {min}–{max} 范围内。"));
        return value;
    }

    private static string StatusName(TransactionStatus status) => StatusLabel(status);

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
        public string Name => PointLabel(Point.Name, Point.Address, WorkbenchLanguage.Current.UseChinese);
        public string Type => Point.Type.ToString();
        public string Raw => Point.LastValue is { } value ? string.Join(" ", value.RawWords.Select(word => $"0x{word:X4}")) : "—";
        public string Value => Point.LastValue?.Value ?? "—";
        public string Updated => Point.Updated?.ToLocalTime().ToString("HH:mm:ss", CultureInfo.InvariantCulture) ?? "—";
        public string Status => Point.Status is { } status ? StatusName(status) : T("Not read", "未读取");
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
