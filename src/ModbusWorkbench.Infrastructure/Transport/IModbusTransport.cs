using ModbusWorkbench.Core;

namespace ModbusWorkbench.Infrastructure.Transport;

public interface IModbusTransport : IAsyncDisposable
{
    ConnectionSettings Settings { get; }
    bool IsConnected { get; }
    Task ConnectAsync(CancellationToken cancellationToken = default);
    Task DisconnectAsync();
    Task<ExchangeResult> ExchangeAsync(ModbusRequest request, CancellationToken cancellationToken = default);
}
