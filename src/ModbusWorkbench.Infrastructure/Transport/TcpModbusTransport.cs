using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using ModbusWorkbench.Core;

using static ModbusWorkbench.Core.WorkbenchLanguage;

namespace ModbusWorkbench.Infrastructure.Transport;

public sealed class TcpModbusTransport(ConnectionSettings settings) : IModbusTransport
{
    private const int MbapPrefixSize = 6;
    private const int MaxAduSize = 260;
    private readonly SemaphoreSlim gate = new(1, 1);
    private TcpClient? client;
    private ushort transactionId;
    private bool disposed;

    public ConnectionSettings Settings { get; } = settings;
    public bool IsConnected => client?.Connected == true;

    public async Task ConnectAsync(CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            Close();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Settings.TimeoutMs);
            var connecting = new TcpClient { NoDelay = true };
            try
            {
                await connecting.ConnectAsync(Settings.Host, Settings.Port, deadline.Token).ConfigureAwait(false);
                client = connecting;
                transactionId = 0;
            }
            catch (Exception exception)
            {
                connecting.Dispose();
                if (exception is OperationCanceledException && !cancellationToken.IsCancellationRequested)
                {
                    throw new TimeoutException(T($"Connection to {Settings.Host}:{Settings.Port} timed out after {Settings.TimeoutMs} ms.", $"连接 {Settings.Host}:{Settings.Port} 超时（{Settings.TimeoutMs} ms）。"), exception);
                }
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
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var connection = client;
            if (connection?.Connected != true)
            {
                Close();
                return new ExchangeResult(TransactionStatus.TransportError, [], [], TimeSpan.Zero, Detail: T("TCP is not connected.", "TCP 尚未连接。"));
            }

            ushort expectedId = unchecked(++transactionId);
            byte[] tx = ModbusCodec.EncodeTcpFrame(expectedId, request.UnitId, pdu);
            byte[] receiveBuffer = new byte[MaxAduSize];
            int received = 0;
            bool sendStarted = false;
            bool sendCompleted = false;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Settings.TimeoutMs);
            long start = Stopwatch.GetTimestamp();
            try
            {
                NetworkStream stream = connection.GetStream();
                deadline.Token.ThrowIfCancellationRequested();
                sendStarted = true;
                await stream.WriteAsync(tx, deadline.Token).ConfigureAwait(false);
                sendCompleted = true;
                while (true)
                {
                    received = 0;
                    await ReadUntilAsync(stream, MbapPrefixSize).ConfigureAwait(false);
                    int length = BinaryPrimitives.ReadUInt16BigEndian(receiveBuffer.AsSpan(4, 2));
                    if (length < 2 || length > MaxAduSize - MbapPrefixSize)
                    {
                        throw new ModbusFrameException(T("The MBAP length must be between 2 and 254.", "MBAP 长度超出 2–254。"));
                    }

                    await ReadUntilAsync(stream, MbapPrefixSize + length).ConfigureAwait(false);
                    if (BinaryPrimitives.ReadUInt16BigEndian(receiveBuffer) != expectedId)
                    {
                        continue;
                    }

                    TcpFrame frame = ModbusCodec.DecodeTcpFrame(receiveBuffer.AsSpan(0, received));
                    if (frame.UnitId != request.UnitId)
                    {
                        throw new ModbusFrameException(T("The TCP response Unit ID does not match the request.", "TCP 应答 Unit ID 与请求不符。"));
                    }

                    ModbusResponse response = ModbusCodec.DecodeResponse(request, frame.Pdu);
                    return Result(response.ExceptionCode is null ? TransactionStatus.Success : TransactionStatus.DeviceException, response);
                }
            }
            catch (OperationCanceledException)
            {
                bool cancelled = cancellationToken.IsCancellationRequested;
                // At an ADU boundary, a late reply can be drained and ignored by transaction ID.
                bool keepConnection = !cancelled && !request.IsWrite && sendCompleted
                    && received == 0 && connection.Connected;
                if (!keepConnection)
                {
                    Close();
                }

                return cancelled
                    ? Result(TransactionStatus.Cancelled, detail: T("The transaction was cancelled.", "事务已取消。"))
                    : Result(TransactionStatus.Timeout, detail: keepConnection ? T("Response timed out. The connection remains open.", "等待应答超时，连接保持。") : T("Response timed out.", "等待应答超时。"));
            }
            catch (ModbusFrameException exception)
            {
                Close();
                return Result(TransactionStatus.FrameError, detail: exception.Message);
            }
            catch (Exception exception) when (exception is SocketException or IOException or InvalidOperationException)
            {
                Close();
                return Result(TransactionStatus.TransportError, detail: exception.Message);
            }

            async Task ReadUntilAsync(NetworkStream stream, int targetSize)
            {
                while (received < targetSize)
                {
                    int count = await stream.ReadAsync(
                        receiveBuffer.AsMemory(received, targetSize - received), deadline.Token).ConfigureAwait(false);
                    if (count == 0)
                    {
                        throw new IOException(T("The remote endpoint closed the TCP connection before the response was complete.", "对端在应答完成前关闭了 TCP 连接。"));
                    }

                    received += count;
                }
            }

            ExchangeResult Result(TransactionStatus status, ModbusResponse? response = null, string? detail = null)
            {
                if (sendStarted && request.IsWrite && status is
                        TransactionStatus.Timeout or TransactionStatus.Cancelled or
                        TransactionStatus.FrameError or TransactionStatus.TransportError)
                {
                    detail += T(" The write outcome is unknown. Verify with a separate read request.", " 写入执行结果未知，请用独立读请求核对。");
                }

                return new ExchangeResult(status, sendStarted ? tx : [], receiveBuffer[..received],
                    sendStarted ? Stopwatch.GetElapsedTime(start) : TimeSpan.Zero, response, detail);
            }
        }
        finally
        {
            gate.Release();
        }
    }

    public async Task DisconnectAsync()
    {
        await gate.WaitAsync().ConfigureAwait(false);
        try
        {
            Close();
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
            Close();
        }
        finally
        {
            gate.Release();
        }
    }

    private void Close()
    {
        client?.Dispose();
        client = null;
    }
}
