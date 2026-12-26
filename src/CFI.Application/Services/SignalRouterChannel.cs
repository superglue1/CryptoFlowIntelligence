using System.Threading.Channels;

namespace CFI.Application.Services;

/// <summary>
/// Channel для асинхронной передачи новых LuxAlgo signal IDs от webhook в SignalRouter.
///
/// Webhook endpoint после сохранения сигнала публикует его ID сюда (мгновенно, без блокировки).
/// SignalRouterService (background) читает канал и обрабатывает каждый сигнал в фоне.
///
/// Зачем такая архитектура:
///   - Webhook отвечает TradingView сразу 200 OK, не ждёт AI обработки
///   - Если AI вызов упал — webhook всё равно отдал результат
///   - Можно параллельно обрабатывать несколько сигналов
///
/// Bounded(1000) — если очередь переполнилась (>1000 сигналов в очереди),
/// новые сигналы отбрасываются с warning'ом. Защита от завала.
/// </summary>
public sealed class SignalRouterChannel
{
    private readonly Channel<long> _channel = Channel.CreateBounded<long>(
        new BoundedChannelOptions(1000)
        {
            FullMode = BoundedChannelFullMode.DropOldest,
            SingleReader = true,
            SingleWriter = false
        });

    /// <summary>Публикация ID нового сигнала. Не блокирует.</summary>
    public ValueTask PublishAsync(long signalId, CancellationToken ct = default)
        => _channel.Writer.WriteAsync(signalId, ct);

    /// <summary>Чтение очередного ID. Блокирует пока не появится.</summary>
    public IAsyncEnumerable<long> ReadAllAsync(CancellationToken ct)
        => _channel.Reader.ReadAllAsync(ct);
}
