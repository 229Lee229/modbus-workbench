namespace ModbusWorkbench.Core;

public enum ProtocolKind
{
    Tcp,
    Rtu
}

public enum FunctionCode : byte
{
    ReadCoils = 0x01,
    ReadDiscreteInputs = 0x02,
    ReadHoldingRegisters = 0x03,
    ReadInputRegisters = 0x04,
    WriteSingleCoil = 0x05,
    WriteSingleRegister = 0x06,
    WriteMultipleCoils = 0x0F,
    WriteMultipleRegisters = 0x10
}

public enum SerialParity
{
    None,
    Odd,
    Even,
    Mark,
    Space
}

public enum SerialStopBits
{
    One,
    OnePointFive,
    Two
}

public enum TransactionStatus
{
    Success,
    Timeout,
    DeviceException,
    FrameError,
    TransportError,
    ConnectionFailed,
    Cancelled
}

public sealed record ConnectionSettings(
    string Name,
    ProtocolKind Protocol,
    string Host = "127.0.0.1",
    int Port = 502,
    string SerialPortName = "COM1",
    int BaudRate = 9600,
    int DataBits = 8,
    SerialParity Parity = SerialParity.Even,
    SerialStopBits StopBits = SerialStopBits.One,
    int TimeoutMs = 1000);

public sealed record ModbusRequest(
    byte UnitId,
    FunctionCode Function,
    ushort Address,
    ushort Quantity,
    ushort[]? Values = null)
{
    public bool IsWrite => Function is
        FunctionCode.WriteSingleCoil or FunctionCode.WriteSingleRegister or
        FunctionCode.WriteMultipleCoils or FunctionCode.WriteMultipleRegisters;
}

public sealed record ModbusResponse(ushort[] Values, byte? ExceptionCode = null);

public sealed record ExchangeResult(
    TransactionStatus Status,
    byte[] Tx,
    byte[] Rx,
    TimeSpan Elapsed,
    ModbusResponse? Response = null,
    string? Detail = null);

public sealed record PointValueSnapshot(
    ushort Address,
    string Name,
    string DataType,
    string Value,
    ushort[] RawWords);

public sealed record TransactionRecord(
    Guid Id,
    Guid SessionId,
    int BatchNumber,
    ConnectionSettings Connection,
    ModbusRequest? Request,
    DateTimeOffset StartedAt,
    ExchangeResult Result,
    int? Round = null,
    int Attempts = 1,
    PointValueSnapshot[]? ParsedValues = null);
