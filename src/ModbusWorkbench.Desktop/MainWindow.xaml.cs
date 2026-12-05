using System.Collections.ObjectModel;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Transport;

namespace ModbusWorkbench.Desktop;

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TransactionRow> rows = [];
    private IModbusTransport? transport;

    public MainWindow()
    {
        InitializeComponent();
        Transactions.ItemsSource = rows;
    }

    private async void ConnectClick(object sender, RoutedEventArgs args)
    {
        try
        {
            SetButtons(busy: true);
            string host = HostInput.Text.Trim();
            if (host.Length == 0)
            {
                throw new ArgumentException("请输入主机名或 IP 地址。");
            }
            int port = ParseNumber(PortInput.Text, 1, 65535, "端口");
            int timeout = ParseNumber(TimeoutInput.Text, 10, 60000, "响应超时");
            if (transport is not null)
            {
                await transport.DisposeAsync();
            }
            transport = new TcpModbusTransport(new ConnectionSettings(host, ProtocolKind.Tcp, Host: host, Port: port, TimeoutMs: timeout));
            StatusText.Text = "正在连接";
            await transport.ConnectAsync();
            StatusText.Text = $"已连接到 {host}:{port}";
        }
        catch (Exception exception)
        {
            StatusText.Text = $"连接失败。{exception.Message}";
        }
        finally
        {
            SetButtons(busy: false);
        }
    }

    private async void DisconnectClick(object sender, RoutedEventArgs args)
    {
        SetButtons(busy: true);
        try
        {
            if (transport is not null)
            {
                await transport.DisconnectAsync();
            }
            StatusText.Text = "已断开连接";
        }
        finally
        {
            SetButtons(busy: false);
        }
    }

    private async void SendClick(object sender, RoutedEventArgs args)
    {
        if (transport?.IsConnected != true)
        {
            return;
        }

        try
        {
            SetButtons(busy: true);
            var request = BuildRequest();
            ModbusCodec.ValidateRequest(request);
            if (request.IsWrite)
            {
                var settings = transport.Settings;
                ushort value = request.Values![0];
                var prompt = $"{settings.Host}:{settings.Port}　Unit ID {request.UnitId}\n保持寄存器 {request.Address}（0x{request.Address:X4}）\n写入 {value}（0x{value:X4}）";
                if (MessageBox.Show(this, prompt, "确认写入", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK)
                {
                    return;
                }
            }

            StatusText.Text = "正在等待设备应答";
            DateTimeOffset startedAt = DateTimeOffset.Now;
            ExchangeResult result = await transport.ExchangeAsync(request);
            var row = new TransactionRow(startedAt, request, result);
            rows.Insert(0, row);
            Transactions.SelectedItem = row;
            StatusText.Text = result.Detail is null ? row.Status : $"{row.Status}。{result.Detail}";
        }
        catch (Exception exception)
        {
            StatusText.Text = exception.Message;
        }
        finally
        {
            SetButtons(busy: false);
        }
    }

    private ModbusRequest BuildRequest()
    {
        byte unit = (byte)ParseNumber(UnitInput.Text, 0, 255, "Unit ID");
        ushort address = (ushort)ParseNumber(AddressInput.Text, 0, 65535, "零基地址");
        if (FunctionInput.SelectedIndex == 1)
        {
            ushort value = (ushort)ParseNumber(ValueInput.Text, 0, 65535, "写入值");
            return new ModbusRequest(unit, FunctionCode.WriteSingleRegister, address, 1, [value]);
        }

        ushort quantity = (ushort)ParseNumber(QuantityInput.Text, 1, 125, "读取数量");
        return new ModbusRequest(unit, FunctionCode.ReadHoldingRegisters, address, quantity);
    }

    private void SetButtons(bool busy)
    {
        bool connected = transport?.IsConnected == true;
        ConnectButton.IsEnabled = !busy && !connected;
        DisconnectButton.IsEnabled = !busy && connected;
        SendButton.IsEnabled = !busy && connected;
        HostInput.IsEnabled = !busy && !connected;
        PortInput.IsEnabled = !busy && !connected;
        TimeoutInput.IsEnabled = !busy && !connected;
    }

    private void FunctionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (QuantityEditor is null || ValueEditor is null)
        {
            return;
        }

        bool write = FunctionInput.SelectedIndex == 1;
        QuantityEditor.Visibility = write ? Visibility.Collapsed : Visibility.Visible;
        ValueEditor.Visibility = write ? Visibility.Visible : Visibility.Collapsed;
    }

    private void TransactionChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Transactions.SelectedItem is not TransactionRow row)
        {
            return;
        }

        var nodes = new List<FrameNode>
        {
            new($"请求　功能码 {row.Function}　Unit ID {row.Unit}",
                [new($"零基地址 {row.Address}（0x{row.Address:X4}）"), new($"数量 {row.Quantity}")])
        };
        if (row.Request.Values is { } written)
        {
            nodes.Add(new FrameNode("请求写入值", written.Select(value => new FrameNode($"{value}（0x{value:X4}）")).ToArray()));
        }
        AddMbap(nodes, "TX", row.Result.Tx);
        AddMbap(nodes, "RX", row.Result.Rx);
        if (row.Result.Response?.ExceptionCode is { } exception)
        {
            nodes.Add(new FrameNode($"设备异常码 0x{exception:X2}"));
        }
        if (row.Result.Status == TransactionStatus.Success && row.Request.IsWrite)
        {
            nodes.Add(new FrameNode("设备写入应答已匹配。可单独发送读取请求核对设备值。"));
        }
        if (!row.Request.IsWrite && row.Result.Response is { Values.Length: > 0 } response)
        {
            var words = response.Values.Select((value, index) =>
            {
                int address = row.Address + index;
                return new FrameNode($"{address}　保持寄存器　UInt16　{value}",
                    [new($"线上地址 0x{address:X4}"), new($"原始值 0x{value:X4}")]);
            }).ToArray();
            nodes.Add(new FrameNode("寄存器值", words));
        }

        PacketTree.ItemsSource = nodes;
        RawFrames.Text = $"TX  {FormatHex(row.Result.Tx)}{Environment.NewLine}{Environment.NewLine}RX  {FormatHex(row.Result.Rx)}";
    }

    private static void AddMbap(List<FrameNode> nodes, string direction, byte[] raw)
    {
        if (raw.Length < 7)
        {
            return;
        }

        try
        {
            var frame = ModbusCodec.DecodeTcpFrame(raw);
            nodes.Add(new FrameNode($"{direction}　MBAP",
                [new($"事务 ID 0x{frame.TransactionId:X4}"), new($"协议 ID 0x{frame.ProtocolId:X4}"),
                 new($"长度 {frame.Length}"), new($"Unit ID {frame.UnitId}")]));
        }
        catch (ModbusFrameException)
        {
            nodes.Add(new FrameNode($"{direction}　MBAP 无法解析"));
        }
    }

    private static int ParseNumber(string text, int min, int max, string name)
    {
        string trimmed = text.Trim();
        bool hex = trimmed.StartsWith("0x", StringComparison.OrdinalIgnoreCase);
        string digits = hex ? trimmed[2..] : trimmed;
        if (!int.TryParse(digits, hex ? NumberStyles.AllowHexSpecifier : NumberStyles.None,
                CultureInfo.InvariantCulture, out int value) || value < min || value > max)
        {
            throw new ArgumentException($"{name}须在 {min}–{max} 范围内。");
        }
        return value;
    }

    private static string FormatHex(byte[] bytes) =>
        bytes.Length == 0 ? "—" : string.Join(" ", bytes.Select(value => value.ToString("X2", CultureInfo.InvariantCulture)));

    protected override async void OnClosed(EventArgs args)
    {
        base.OnClosed(args);
        if (transport is not null)
        {
            await transport.DisposeAsync();
        }
    }

    public sealed record FrameNode(string Label, IReadOnlyList<FrameNode>? Children = null);

    public sealed record TransactionRow(DateTimeOffset StartedAt, ModbusRequest Request, ExchangeResult Result)
    {
        public string Time => StartedAt.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture);
        public byte Unit => Request.UnitId;
        public string Function => $"0x{(byte)Request.Function:X2}";
        public ushort Address => Request.Address;
        public ushort Quantity => Request.Quantity;
        public string Elapsed => Result.Elapsed.TotalMilliseconds.ToString("0.0", CultureInfo.InvariantCulture);

        public string Status => Result.Status switch
        {
            TransactionStatus.Success => "成功",
            TransactionStatus.Timeout => "超时",
            TransactionStatus.DeviceException => "设备异常",
            TransactionStatus.FrameError => "报文错误",
            TransactionStatus.TransportError => "传输错误",
            TransactionStatus.Cancelled => "取消",
            _ => "连接失败"
        };
    }
}
