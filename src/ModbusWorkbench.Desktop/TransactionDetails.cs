using System.Buffers.Binary;
using ModbusWorkbench.Core;

using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Desktop;

public sealed class TransactionDetail(string label, params TransactionDetail[] children)
{
    public string Label { get; } = label;
    public IReadOnlyList<TransactionDetail> Children { get; } = children;
    public string? DecodedValue { get; init; }
    public string? DecodedFormat { get; init; }
    public bool HasDecodedValue => DecodedValue is not null;
}

internal static class TransactionDetails
{
    public static TransactionDetail[] Build(TransactionRecord item)
    {
        var request = item.Request;
        var result = item.Result;
        List<TransactionDetail> nodes = [new(T($"Result · {StatusLabel(result.Status)} / {result.Elapsed.TotalMilliseconds:F2} ms", $"结果 · {StatusLabel(result.Status)} / {result.Elapsed.TotalMilliseconds:F2} ms"),
            new(T($"Connection · {item.Connection.Name}", $"连接 · {item.Connection.Name}")), new(T($"Started · {item.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}", $"开始 · {item.StartedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss.fff}")),
            new(T($"Details · {result.Detail ?? "—"}", $"详情 · {result.Detail ?? "—"}")))];
        if (request is null)
            return nodes.ToArray();

        var tx = MakeHeader(item.Connection.Protocol, result.Tx);
        tx.Add(new(T($"Function code · 0x{(byte)request.Function:X2}", $"功能码 · 0x{(byte)request.Function:X2}")));
        tx.Add(Address(request.Address));
        tx.Add(new(T($"Quantity · {request.Quantity}", $"数量 · {request.Quantity}")));
        if (request.IsWrite && request.Values is { } values)
            tx.Add(new(T($"Requested values · {string.Join(", ", values)}", $"请求值 · {string.Join(", ", values)}")));
        nodes.Add(new(T("TX request", "TX 请求"), tx.ToArray()));

        var rx = MakeHeader(item.Connection.Protocol, result.Rx);
        if (result.Response is { ExceptionCode: byte exception })
            rx.Add(new(T($"Device exception code · 0x{exception:X2}", $"设备异常码 · 0x{exception:X2}")));
        else if (result.Response is { } response && request.IsWrite)
        {
            rx.Add(Address(request.Address));
            rx.Add(new(response.Values.Length == 0 ? T($"Device response · Quantity confirmed {request.Quantity}", $"设备应答 · 确认数量 {request.Quantity}")
                : T($"Device response · Echoed values {string.Join(", ", response.Values)}", $"设备应答 · 回显值 {string.Join(", ", response.Values)}")));
            rx.Add(new(T("Use a separate read request to verify the device value.", "实际设备值可通过独立读请求核对")));
        }
        if (item.ParsedValues is { Length: > 0 } valuesRead)
        {
            var rows = Array.ConvertAll(valuesRead, DecodedRow);
            rx.Add(new(T($"Decoded values · {rows.Length} items", $"解析值 · {rows.Length} 项"), rows));
        }
        if (rx.Count == 0)
            rx.Add(new(T("No response frame", "无响应报文")));
        nodes.Add(new(T("RX response", "RX 响应"), rx.ToArray()));
        return nodes.ToArray();
    }

    private static TransactionDetail DecodedRow(PointValueSnapshot point)
    {
        string address = T($"Address {point.Address}", $"地址 {point.Address}");
        string name = PointLabel(point.Name, point.Address, WorkbenchLanguage.Current.UseChinese);
        string label = name == address ? $"{address} · {point.DataType}" : $"{address} · {name} · {point.DataType}";
        return new TransactionDetail(label, Address(point.Address),
            new(T($"Raw words · {string.Join(" ", point.RawWords.Select(word => $"0x{word:X4}"))}", $"原始字 · {string.Join(" ", point.RawWords.Select(word => $"0x{word:X4}"))}")))
        {
            DecodedValue = point.Value,
            DecodedFormat = point.DataType switch
            {
                nameof(PointDataType.UInt16) or nameof(PointDataType.Int16)
                    or nameof(PointDataType.UInt32) or nameof(PointDataType.Int32) => T("Decimal", "十进制"),
                nameof(PointDataType.Bit) => T("Bit", "位值"),
                nameof(PointDataType.Float32) => T("Float", "浮点"),
                _ => T("Decoded", "解码值")
            }
        };
    }

    private static TransactionDetail Address(ushort address) => new(T($"Wire address · {address} (0x{address:X4})", $"线上地址 · {address} (0x{address:X4})"));

    private static List<TransactionDetail> MakeHeader(ProtocolKind protocol, byte[] bytes)
    {
        if (protocol == ProtocolKind.Tcp && bytes.Length >= 7)
            return [new("MBAP", new(T($"Transaction ID · {BinaryPrimitives.ReadUInt16BigEndian(bytes)}", $"事务标识 · {BinaryPrimitives.ReadUInt16BigEndian(bytes)}")),
                new(T($"Protocol ID · {BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2))}", $"协议标识 · {BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(2))}")),
                new(T($"Length · {BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4))}", $"长度 · {BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(4))}")), new($"Unit ID · {bytes[6]}"))];
        if (protocol == ProtocolKind.Rtu && bytes.Length >= 4)
        {
            ushort crc = BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(bytes.Length - 2));
            ushort computed = ModbusCodec.ComputeCrc(bytes.AsSpan(0, bytes.Length - 2));
            string crcStatus = crc == computed ? T("valid", "通过") : T($"expected 0x{computed:X4}", $"预期 0x{computed:X4}");
            return [new("RTU", new(T($"Unit ID · {bytes[0]}", $"站号 · {bytes[0]}")),
                new($"CRC · 0x{crc:X4} ({crcStatus})"))];
        }
        return [];
    }
}
