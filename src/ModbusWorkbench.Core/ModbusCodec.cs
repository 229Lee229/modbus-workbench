using System.Buffers.Binary;

using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Core;

public sealed class ModbusFrameException(string message) : Exception(message);

public sealed record TcpFrame(ushort TransactionId, ushort ProtocolId, ushort Length, byte UnitId, byte[] Pdu);
public sealed record RtuFrame(byte UnitId, byte[] Pdu, ushort Crc);

public static class ModbusCodec
{
    public static bool IsRead(FunctionCode function) => function is
        FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs or
        FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters;

    public static bool IsCoil(FunctionCode function) => function is
        FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs or
        FunctionCode.WriteSingleCoil or FunctionCode.WriteMultipleCoils;

    public static int MaxQuantity(FunctionCode function) => function switch
    {
        FunctionCode.ReadCoils or FunctionCode.ReadDiscreteInputs => 2000,
        FunctionCode.ReadHoldingRegisters or FunctionCode.ReadInputRegisters => 125,
        FunctionCode.WriteSingleCoil or FunctionCode.WriteSingleRegister => 1,
        FunctionCode.WriteMultipleCoils => 1968,
        FunctionCode.WriteMultipleRegisters => 123,
        _ => throw new ArgumentOutOfRangeException(nameof(function))
    };

    public static void ValidateRequest(ModbusRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        int max = MaxQuantity(request.Function);
        if (request.Quantity == 0 || request.Quantity > max ||
            (int)request.Address + request.Quantity > ushort.MaxValue + 1)
        {
            throw new ArgumentOutOfRangeException(nameof(request), T("Quantity exceeds the function or address range limit.", "数量超出功能码或地址范围允许的上限。"));
        }

        if (request.IsWrite)
        {
            if (request.Values is not { } values || values.Length != request.Quantity)
            {
                throw new ArgumentException(T("The number of write values does not match the request quantity.", "写入值数量与请求数量不一致。"), nameof(request));
            }

            if (IsCoil(request.Function) && values.Any(value => value > 1))
            {
                throw new ArgumentException(T("Coil values must be 0 or 1.", "线圈值须为 0 或 1。"), nameof(request));
            }
        }
        else if (request.Values is { Length: > 0 })
        {
            throw new ArgumentException(T("Read requests do not accept write values.", "读取请求不接受写入值。"), nameof(request));
        }
    }

    public static byte[] EncodeRequestPdu(ModbusRequest request)
    {
        ValidateRequest(request);
        int byteCount = request.Function switch
        {
            FunctionCode.WriteMultipleCoils => (request.Quantity + 7) / 8,
            FunctionCode.WriteMultipleRegisters => request.Quantity * 2,
            _ => 0
        };
        byte[] pdu = new byte[byteCount == 0 ? 5 : 6 + byteCount];
        pdu[0] = (byte)request.Function;
        WriteWord(pdu.AsSpan(1), request.Address);
        ushort word = request.Function switch
        {
            FunctionCode.WriteSingleCoil => request.Values![0] == 1 ? (ushort)0xFF00 : (ushort)0,
            FunctionCode.WriteSingleRegister => request.Values![0],
            _ => request.Quantity
        };
        WriteWord(pdu.AsSpan(3), word);

        if (byteCount == 0)
        {
            return pdu;
        }

        pdu[5] = checked((byte)byteCount);
        ushort[] values = request.Values!;
        for (int index = 0; index < values.Length; index++)
        {
            if (request.Function == FunctionCode.WriteMultipleCoils)
            {
                pdu[6 + index / 8] |= (byte)(values[index] << (index % 8));
            }
            else
            {
                WriteWord(pdu.AsSpan(6 + 2 * index), values[index]);
            }
        }

        return pdu;
    }

    public static ModbusResponse DecodeResponse(ModbusRequest request, ReadOnlySpan<byte> pdu)
    {
        ValidateRequest(request);
        if (pdu.Length == 2 && pdu[0] == ((byte)request.Function | 0x80) && pdu[1] != 0)
        {
            return new ModbusResponse([], pdu[1]);
        }

        if (pdu.IsEmpty || pdu[0] != (byte)request.Function)
        {
            throw new ModbusFrameException(T("The response function code does not match the request.", "应答功能码与请求不符。"));
        }

        if (request.IsWrite)
        {
            byte[] expected = EncodeRequestPdu(request);
            if (pdu.Length != 5 || !pdu.SequenceEqual(expected.AsSpan(0, 5)))
            {
                throw new ModbusFrameException(T("The write response address or echoed value does not match the request.", "写入应答的地址或回显值与请求不符。"));
            }

            return new ModbusResponse([]);
        }

        bool bitData = IsCoil(request.Function);
        int count = bitData ? (request.Quantity + 7) / 8 : request.Quantity * 2;
        if (pdu.Length != 2 + count || pdu[1] != count)
        {
            throw new ModbusFrameException(T("The read response byte count does not match the request quantity.", "读取应答的字节数与请求数量不符。"));
        }

        int finalBitCount = request.Quantity % 8;
        if (bitData && finalBitCount != 0 && (pdu[^1] >> finalBitCount) != 0)
        {
            throw new ModbusFrameException(T("Coil response padding bits must be zero.", "线圈应答的填充位须为 0。"));
        }

        var values = new ushort[request.Quantity];
        for (int index = 0; index < values.Length; index++)
        {
            values[index] = bitData
                ? (ushort)((pdu[2 + index / 8] >> (index % 8)) & 1)
                : ReadWord(pdu[(2 + index * 2)..]);
        }

        return new ModbusResponse(values);
    }

    public static byte[] EncodeTcpFrame(ushort transactionId, byte unitId, ReadOnlySpan<byte> pdu)
    {
        ValidatePduSize(pdu);
        byte[] frame = new byte[7 + pdu.Length];
        WriteWord(frame, transactionId);
        WriteWord(frame.AsSpan(4), checked((ushort)(pdu.Length + 1)));
        frame[6] = unitId;
        pdu.CopyTo(frame.AsSpan(7));
        return frame;
    }

    public static TcpFrame DecodeTcpFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length is < 8 or > 260)
        {
            throw new ModbusFrameException(T("The TCP ADU length is outside the allowed range.", "TCP ADU 长度超出允许范围。"));
        }

        ushort protocol = ReadWord(frame[2..]);
        ushort length = ReadWord(frame[4..]);
        if (protocol != 0 || frame.Length != length + 6)
        {
            throw new ModbusFrameException(T("The MBAP protocol identifier or length is invalid.", "MBAP 协议号或长度不正确。"));
        }

        return new TcpFrame(ReadWord(frame), protocol, length, frame[6], frame[7..].ToArray());
    }

    public static byte[] EncodeRtuFrame(byte unitId, ReadOnlySpan<byte> pdu)
    {
        ValidatePduSize(pdu);
        byte[] frame = new byte[3 + pdu.Length];
        frame[0] = unitId;
        pdu.CopyTo(frame.AsSpan(1));
        BinaryPrimitives.WriteUInt16LittleEndian(frame.AsSpan(frame.Length - 2), ComputeCrc(frame.AsSpan(0, frame.Length - 2)));
        return frame;
    }

    public static RtuFrame DecodeRtuFrame(ReadOnlySpan<byte> frame)
    {
        if (frame.Length is < 4 or > 256)
        {
            throw new ModbusFrameException(T("The RTU ADU length is outside the allowed range.", "RTU ADU 长度超出允许范围。"));
        }

        ushort crc = BinaryPrimitives.ReadUInt16LittleEndian(frame[^2..]);
        if (ComputeCrc(frame[..^2]) != crc)
        {
            throw new ModbusFrameException(T("The RTU CRC check failed.", "RTU CRC 校验失败。"));
        }

        return new RtuFrame(frame[0], frame[1..^2].ToArray(), crc);
    }

    public static ushort ComputeCrc(ReadOnlySpan<byte> bytes)
    {
        ushort crc = ushort.MaxValue;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (ushort)((crc >> 1) ^ ((crc & 1) == 1 ? 0xA001 : 0));
            }
        }

        return crc;
    }

    private static void ValidatePduSize(ReadOnlySpan<byte> pdu)
    {
        if (pdu.Length is < 1 or > 253)
        {
            throw new ArgumentOutOfRangeException(nameof(pdu));
        }
    }

    private static ushort ReadWord(ReadOnlySpan<byte> bytes) => BinaryPrimitives.ReadUInt16BigEndian(bytes);
    private static void WriteWord(Span<byte> bytes, ushort value) => BinaryPrimitives.WriteUInt16BigEndian(bytes, value);
}
