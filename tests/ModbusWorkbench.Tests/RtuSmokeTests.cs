using System.Threading.Channels;
using ModbusWorkbench.Core;
using ModbusWorkbench.Infrastructure.Transport;

internal static class RtuSmokeTests
{
    public static async Task RunAsync()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        int sends = 0;
        int opened = 0;
        await using var transport = new RtuModbusTransport(
            new("Simulated serial", ProtocolKind.Rtu, TimeoutMs: 150),
            configuration =>
            {
                opened++;
                return new SimulatedChannel((channel, request) =>
                {
                    RtuFrame frame = ModbusCodec.DecodeRtuFrame(request);
                    int attempt = ++sends;
                    if (attempt == 4)
                    {
                        throw new IOException("Simulated serial adapter disconnected.");
                    }

                    byte value = attempt == 3 ? (byte)0x22 : (byte)0x11;
                    byte[] reply = ModbusCodec.EncodeRtuFrame(frame.UnitId, [0x03, 0x02, 0, value]);
                    if (attempt == 1)
                    {
                        reply[^1] ^= 1;
                    }
                    if (attempt == 2)
                    {
                        _ = channel.DeliverLater(reply, deadline.Token);
                    }
                    else
                    {
                        channel.Deliver(reply);
                    }
                });
            });

        var request = new ModbusRequest(1, FunctionCode.ReadHoldingRegisters, 144, 1);
        await transport.ConnectAsync(deadline.Token);
        Expect((await transport.ExchangeAsync(request, deadline.Token)).Status == TransactionStatus.FrameError, "RTU detects bad CRC");
        Expect((await transport.ExchangeAsync(request, deadline.Token)).Status == TransactionStatus.Timeout, "RTU request times out");
        ExchangeResult result = await transport.ExchangeAsync(request, deadline.Token);
        Expect(result.Status == TransactionStatus.Success && result.Response?.Values.Single() == 0x22,
            "RTU discards late response before same-function next request");
        Expect((await transport.ExchangeAsync(request, deadline.Token)).Status == TransactionStatus.TransportError && !transport.IsConnected,
            "RTU link closes after a transport failure");
        await transport.ConnectAsync(deadline.Token);
        Expect((await transport.ExchangeAsync(request, deadline.Token)).Status == TransactionStatus.Success && opened == 2,
            "RTU continues after serial adapter reconnect");
        Console.WriteLine("Five RTU simulated-channel checks passed.");
    }

    private static void Expect(bool passed, string description)
    {
        if (!passed)
        {
            throw new InvalidOperationException(description);
        }
    }

    private sealed class SimulatedChannel(Action<SimulatedChannel, byte[]> onWrite) : ISerialChannel
    {
        private readonly Channel<byte> incoming = Channel.CreateUnbounded<byte>();

        public bool IsOpen { get; private set; }

        public Task OpenAsync(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            IsOpen = true;
            return Task.CompletedTask;
        }

        public async ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken)
        {
            byte value = await incoming.Reader.ReadAsync(cancellationToken);
            destination.Span[0] = value;
            return 1;
        }

        public ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onWrite(this, source.ToArray());
            return ValueTask.CompletedTask;
        }

        public void DiscardInput()
        {
            while (incoming.Reader.TryRead(out _))
            {
            }
        }

        public void Deliver(byte[] frame)
        {
            foreach (byte value in frame)
            {
                incoming.Writer.TryWrite(value);
            }
        }

        public async Task DeliverLater(byte[] frame, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(220), cancellationToken);
            Deliver(frame);
        }

        public ValueTask DisposeAsync()
        {
            IsOpen = false;
            incoming.Writer.TryComplete();
            return ValueTask.CompletedTask;
        }
    }
}
