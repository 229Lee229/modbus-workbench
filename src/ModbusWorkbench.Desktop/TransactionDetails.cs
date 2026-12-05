using System.Buffers.Binary;
using ModbusWorkbench.Core;

namespace ModbusWorkbench.Desktop;

public sealed class TransactionDetail(string label, params TransactionDetail[] children)
{
    public string Label { get; } = label;
    public IReadOnlyList<TransactionDetail> Children { get; } = children;
}

internal static class TransactionDetails
{
    public static TransactionDetail[] Build(TransactionRecord item)
    {
        var request = item.Request;
        var result = item.Result;
        List<TransactionDetail> nodes = [new($"结果 · {result.Status} / {result.Elapsed.TotalMilliseconds:F2} ms",
            new($"连接 · {item.Connection.Name}"), new($"开始 · {item.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}"),
            new($"详情 · {result.Detail ?? "—"}"))];
        if (request is null)
            return nodes.ToArray();

        var tx = MakeHeader(item.Connection.Protocol, result.Tx);
        tx.Add(new($"功能码 · 0x{(byte)request.Function:X2}"));
        tx.Add(Address(request.Address));
        tx.Add(new($"数量 · {request.Quantity}"));
        if (request.IsWrite && request.Values is { } values)
            tx.Add(new($"请求值 · {string.Join(", ", values)}"));
        nodes.Add(new("TX 请求", tx.ToArray()));

        var rx = MakeHeader(item.Connection.Protocol, result.Rx);
        if (result.Response is { ExceptionCode: byte exception })
            rx.Add(new($"设备异常码 · 0x{exception:X2}"));
        else if (result.Response is { } response && request.IsWrite)
        {
            rx.Add(Address(request.Address));
            rx.Add(new(response.Values.Length == 0 ? $"设备应答 · 确认数量 {request.Quantity}"
                : $"设备应答 · 回显值 {string.Join(", ", response.Values)}"));
            rx.Add(new("实际设备值可通过独立读请求核对"));
        }
        if (item.ParsedValues is { Length: > 0 } valuesRead)
        {
            var rows = valuesRead.Select(value => new TransactionDetail(
                $"{value.Address} · {value.Name} · {value.DataType} · {value.Value}", Address(value.Address),
                new($"原始字 · {string.Join(" ", value.RawWords.Select(word => $"0x{word:X4}"))}"))).ToArray();
            rx.Add(new($"解析值 · {rows.Length} 项", rows));
        }
        if (rx.Count == 0)
            rx.Add(new("无响应报文"));
        nodes.Add(new("RX 响应", rx.ToArray()));
        return nodes.ToArray();
    }

    private static TransactionDetail Address(ushort address) => new($"线上地址 · {address} (0x{address:X4})");

    private static List<TransactionDetail> MakeHeader(ProtocolKind protocol, byte[] bytes)
    {
        if (protocol == ProtocolKind.Tcp && bytes.Length >= 7)
            return [new("MBAP", new($"事务标识 · {BinaryPrimitives.ReadUInt16BigEndian(bytes)}"),
                new($"协议标识 · {BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2))}"),
                new($"长度 · {BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4))}"), new($"Unit ID · {bytes[6]}"))];
        if (protocol == ProtocolKind.Rtu && bytes.Length >= 4)
        {
            ushort crc = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(bytes.Length - 2));
            ushort computed = ModbusCodec.ComputeCrc(bytes.AsSpan(0, bytes.Length - 2));
            return [new("RTU", new($"站号 · {bytes[0]}"),
                new($"CRC · 0x{crc:X4} ({(crc == computed ? "通过" : $"预期 0x{computed:X4}")})"))];
        }
        return [];
    }
}
