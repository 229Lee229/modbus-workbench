using System.IO.Ports;
using ModbusWorkbench.Core;

namespace ModbusWorkbench.Infrastructure.Transport;

public interface ISerialChannel : IAsyncDisposable
{
    bool IsOpen { get; }
    Task OpenAsync(CancellationToken cancellationToken);
    ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken);
    ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken);
    void DiscardInput();
}

internal sealed class WindowsSerialChannel(ConnectionSettings settings) : ISerialChannel
{
    private readonly SerialPort port = new(
        settings.SerialPortName,
        settings.BaudRate,
        Enum.Parse<Parity>(settings.Parity.ToString()),
        settings.DataBits,
        Enum.Parse<StopBits>(settings.StopBits.ToString()))
    {
        ReadTimeout = 25,
        WriteTimeout = settings.TimeoutMs
    };

    public bool IsOpen => port.IsOpen;

    public Task OpenAsync(CancellationToken cancellationToken) =>
        Task.Run(port.Open, cancellationToken);

    public ValueTask<int> ReadAsync(Memory<byte> destination, CancellationToken cancellationToken) =>
        new(Task.Run(() => Read(destination, cancellationToken), cancellationToken));

    public ValueTask WriteAsync(ReadOnlyMemory<byte> source, CancellationToken cancellationToken) =>
        new(Task.Run(() =>
        {
            byte[] bytes = source.ToArray();
            port.Write(bytes, 0, bytes.Length);
        }, cancellationToken));

    public void DiscardInput() => port.DiscardInBuffer();

    public ValueTask DisposeAsync() => new(Task.Run(port.Dispose));

    private int Read(Memory<byte> destination, CancellationToken cancellationToken)
    {
        byte[] buffer = new byte[destination.Length];
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                int count = port.Read(buffer, 0, buffer.Length);
                buffer.AsMemory(0, count).CopyTo(destination);
                return count;
            }
            catch (TimeoutException)
            {
                // The bounded synchronous read lets the Windows serial adapter observe cancellation.
            }
        }
    }
}
