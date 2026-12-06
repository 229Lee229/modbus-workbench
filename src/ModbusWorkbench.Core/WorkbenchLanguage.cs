using System.ComponentModel;

namespace ModbusWorkbench.Core;

public sealed class WorkbenchLanguage : INotifyPropertyChanged
{
    public static WorkbenchLanguage Current { get; } = new();

    private bool useChinese;

    private WorkbenchLanguage()
    {
    }

    public bool UseChinese
    {
        get => Volatile.Read(ref useChinese);
        set
        {
            if (UseChinese == value)
                return;

            Volatile.Write(ref useChinese, value);
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(UseChinese)));
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public static string T(string english, string chinese) => Select(Current.UseChinese, english, chinese);

    public static string Select(bool useChinese, string english, string chinese) => useChinese ? chinese : english;

    public static string StatusLabel(TransactionStatus status) => StatusLabel(status, Current.UseChinese);

    public static string StatusLabel(TransactionStatus status, bool chinese) => status switch
    {
        TransactionStatus.Success => Select(chinese, "Success", "成功"),
        TransactionStatus.Timeout => Select(chinese, "Timeout", "超时"),
        TransactionStatus.DeviceException => Select(chinese, "Device exception", "设备异常"),
        TransactionStatus.FrameError => Select(chinese, "Frame error", "报文错误"),
        TransactionStatus.TransportError => Select(chinese, "Transport error", "传输错误"),
        TransactionStatus.Cancelled => Select(chinese, "Cancelled", "取消"),
        _ => Select(chinese, "Connection failed", "连接失败")
    };

    public static string PointLabel(string? name, ushort address, bool chinese)
    {
        string english = $"Address {address}";
        string translated = $"地址 {address}";
        return string.IsNullOrWhiteSpace(name) || name == english || name == translated
            ? Select(chinese, english, translated)
            : name;
    }
}
