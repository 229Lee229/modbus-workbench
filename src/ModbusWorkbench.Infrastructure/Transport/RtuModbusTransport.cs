using System.Diagnostics;
using ModbusWorkbench.Core;

using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Infrastructure.Transport;

public sealed class RtuModbusTransport(
    ConnectionSettings settings,
    Func<ConnectionSettings, ISerialChannel>? channelFactory = null) : IModbusTransport
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Func<ConnectionSettings, ISerialChannel> makeChannel =
        channelFactory ?? (configuration => new WindowsSerialChannel(configuration));
    private ISerialChannel? channel;
    private bool disposed;
    private bool needsRecovery;
    private long lastTraffic;

    public ConnectionSettings Settings { get; } = settings;
    public bool IsConnected => channel?.IsOpen == true;

    private TimeSpan SilentInterval
    {
        get
        {
            double stopBits = Settings.StopBits switch { SerialStopBits.Two => 2, SerialStopBits.OnePointFive => 1.5, _ => 1 };
            double bits = 1 + Settings.DataBits + stopBits + (Settings.Parity == SerialParity.None ? 0 : 1);
            return TimeSpan.FromMilliseconds(Settings.BaudRate > 19200 ? 1.75 : bits * 3500 / Settings.BaudRate);
        }
    }

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            await CloseAsync().ConfigureAwait(false);
            if (Settings.DataBits != 8 || Settings.BaudRate <= 0 || Settings.TimeoutMs <= 0)
            {
                throw new ArgumentException(T("RTU uses 8 data bits. Baud rate and timeout must be positive.", "RTU 使用 8 位数据。波特率和超时须为正数。"));
            }

            var opening = makeChannel(Settings);
            try
            {
                await opening.OpenAsync(cancellationToken).ConfigureAwait(false);
                opening.DiscardInput();
                channel = opening;
                lastTraffic = Stopwatch.GetTimestamp();
                needsRecovery = false;
            }
            catch
            {
                await opening.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task<ExchangeResult> ExchangeAsync(
        ModbusRequest request, CancellationToken cancellationToken = default)
    {
        byte[] pdu = ModbusCodec.EncodeRequestPdu(request);
        if (request.UnitId is 0 or > 247)
        {
            throw new ArgumentOutOfRangeException(nameof(request), T("RTU unicast requires Unit ID 1–247.", "RTU 单播站号须为 1–247。"));
        }

        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (channel?.IsOpen != true)
            {
                return new ExchangeResult(TransactionStatus.TransportError, [], [], TimeSpan.Zero, Detail: T("The serial port is not open.", "串口尚未打开。"));
            }

            byte[] tx = ModbusCodec.EncodeRtuFrame(request.UnitId, pdu);
            var received = new List<byte>(256);
            long start = 0;
            try
            {
                if (needsRecovery)
                {
                    await RecoverAsync(channel, cancellationToken).ConfigureAwait(false);
                    needsRecovery = false;
                }

                TimeSpan remaining = SilentInterval - Stopwatch.GetElapsedTime(lastTraffic);
                if (remaining > TimeSpan.Zero)
                {
                    await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
                }

                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                deadline.CancelAfter(Settings.TimeoutMs);
                start = Stopwatch.GetTimestamp();
                await channel.WriteAsync(tx, deadline.Token).ConfigureAwait(false);
                await ReadBytes(channel, received, 2, deadline.Token).ConfigureAwait(false);
                byte function = received[1];

                int targetLength = 0;
                if ((function & 0x80) != 0)
                {
                    targetLength = 5;
                }
                else if (ModbusCodec.IsRead((FunctionCode)function))
                {
                    await ReadBytes(channel, received, 3, deadline.Token).ConfigureAwait(false);
                    targetLength = received[2] + 5;
                }
                else if ((FunctionCode)function is FunctionCode.WriteSingleCoil or FunctionCode.WriteSingleRegister
                             or FunctionCode.WriteMultipleCoils or FunctionCode.WriteMultipleRegisters)
                {
                    targetLength = 8;
                }

                if (targetLength is < 5 or > 256)
                {
                    throw new ModbusFrameException(T("The RTU response function code or frame length is invalid.", "RTU 应答功能码或报文长度不正确。"));
                }

                await ReadBytes(channel, received, targetLength, deadline.Token).ConfigureAwait(false);
                RtuFrame frame = ModbusCodec.DecodeRtuFrame(received.ToArray());
                if (frame.UnitId != request.UnitId)
                {
                    throw new ModbusFrameException(T("The RTU response Unit ID does not match the request.", "RTU 应答站号与请求不符。"));
                }

                ModbusResponse response = ModbusCodec.DecodeResponse(request, frame.Pdu);
                return Result(response.ExceptionCode is null ? TransactionStatus.Success : TransactionStatus.DeviceException, response);
            }
            catch (Exception exception) when (exception is OperationCanceledException or TimeoutException)
            {
                needsRecovery |= start != 0;
                return cancellationToken.IsCancellationRequested
                    ? Result(TransactionStatus.Cancelled, detail: T("The transaction was cancelled.", "事务已取消。"))
                    : Result(TransactionStatus.Timeout, detail: request.IsWrite ? T("Response timed out. The write outcome is unknown.", "等待应答超时，写入执行结果未知。") : T("Response timed out.", "等待应答超时。"));
            }
            catch (ModbusFrameException exception)
            {
                needsRecovery = true;
                return Result(TransactionStatus.FrameError, detail: exception.Message);
            }
            catch (Exception exception) when (exception is IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                await CloseAsync().ConfigureAwait(false);
                return Result(TransactionStatus.TransportError, detail: exception.Message);
            }
            finally
            {
                lastTraffic = Stopwatch.GetTimestamp();
            }

            ExchangeResult Result(TransactionStatus status, ModbusResponse? response = null, string? detail = null) =>
                new(status, start == 0 ? [] : tx, received.ToArray(),
                    start == 0 ? TimeSpan.Zero : Stopwatch.GetElapsedTime(start), response, detail);
        }
        finally
        {
            gate.Release();
        }
    }

    private async Task RecoverAsync(ISerialChannel active, CancellationToken cancellationToken)
    {
        // RTU does not carry a transaction identifier. Drain a full timeout window before the next send.
        using var window = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        window.CancelAfter(Settings.TimeoutMs);
        byte[] discard = new byte[256];
        try
        {
            while (true)
            {
                await active.ReadAsync(discard, window.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(SilentInterval, cancellationToken).ConfigureAwait(false);
            active.DiscardInput();
        }
    }

    private static async Task ReadBytes(
        ISerialChannel active, List<byte> received, int required, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[required - received.Count];
        int offset = 0;
        while (offset < buffer.Length)
        {
            int count = await active.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
            if (count <= 0)
            {
                throw new IOException(T("The serial port was closed.", "串口已关闭。"));
            }

            for (int index = 0; index < count; index++)
            {
                received.Add(buffer[offset + index]);
            }

            offset += count;
        }
    }

    public async Task DisconnectAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            disposed = true;
            await CloseAsync().ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    private async ValueTask CloseAsync()
    {
        var closing = channel;
        channel = null;
        if (closing is not null)
        {
            try
            {
                await closing.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException)
            {
                // Windows can report a final I/O error when the USB adapter has already been removed.
            }
        }
    }
}
