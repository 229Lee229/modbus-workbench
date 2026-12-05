using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using ModbusWorkbench.Core;

namespace ModbusWorkbench.Infrastructure.Transport;

public sealed class TcpModbusTransport(ConnectionSettings settings) : IModbusTransport
{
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
            catch
            {
                connecting.Dispose();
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
            if (client?.Connected != true)
            {
                return new ExchangeResult(TransactionStatus.TransportError, [], [], TimeSpan.Zero, Detail: "TCP 尚未连接。");
            }

            ushort expectedId = unchecked(++transactionId);
            byte[] tx = ModbusCodec.EncodeTcpFrame(expectedId, request.UnitId, pdu);
            byte[] rx = [];
            NetworkStream stream = client.GetStream();
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(Settings.TimeoutMs);
            long start = Stopwatch.GetTimestamp();
            try
            {
                await stream.WriteAsync(tx, deadline.Token).ConfigureAwait(false);
                while (true)
                {
                    byte[] header = new byte[6];
                    await stream.ReadExactlyAsync(header, deadline.Token).ConfigureAwait(false);
                    rx = header;
                    int length = BinaryPrimitives.ReadUInt16BigEndian(header.AsSpan(4));
                    if (length is < 2 or > 254)
                    {
                        throw new ModbusFrameException("MBAP 长度超出 2–254。");
                    }

                    rx = new byte[6 + length];
                    header.CopyTo(rx, 0);
                    await stream.ReadExactlyAsync(rx.AsMemory(6), deadline.Token).ConfigureAwait(false);
                    TcpFrame frame = ModbusCodec.DecodeTcpFrame(rx);
                    if (frame.TransactionId != expectedId)
                    {
                        continue;
                    }

                    if (frame.UnitId != request.UnitId)
                    {
                        throw new ModbusFrameException("TCP 应答 Unit ID 与请求不符。");
                    }

                    ModbusResponse response = ModbusCodec.DecodeResponse(request, frame.Pdu);
                    return Result(response.ExceptionCode is null ? TransactionStatus.Success : TransactionStatus.DeviceException, response);
                }
            }
            catch (OperationCanceledException)
            {
                // A cancelled read may have consumed a partial ADU. Reconnect to start on a clean byte stream.
                Close();
                return cancellationToken.IsCancellationRequested
                    ? Result(TransactionStatus.Cancelled, detail: "事务已取消。")
                    : Result(TransactionStatus.Timeout, detail: request.IsWrite ? "等待应答超时，写入执行结果未知。" : "等待应答超时。");
            }
            catch (ModbusFrameException exception)
            {
                Close();
                return Result(TransactionStatus.FrameError, detail: exception.Message);
            }
            catch (Exception exception) when (exception is SocketException or IOException or ObjectDisposedException)
            {
                Close();
                return Result(TransactionStatus.TransportError, detail: exception.Message);
            }

            ExchangeResult Result(TransactionStatus status, ModbusResponse? response = null, string? detail = null) =>
                new(status, tx, rx, Stopwatch.GetElapsedTime(start), response, detail);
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
