using System.Globalization;
using System.Text.Json;
using CFI.Application.Abstractions;
using Microsoft.Extensions.Logging;

namespace CFI.Infrastructure.MarketData;

/// <summary>
/// Берёт цену напрямую с Binance Futures REST: GET /fapi/v1/klines?interval=1m&amp;limit=N.
/// Klines возвращают [openTime, open, high, low, close, volume, ...] — берём high(2)/low(3)/close(4).
/// Зарегистрирован через AddHttpClient — HttpClient инжектится фабрикой.
/// </summary>
public sealed class BinancePriceService : IBinancePriceService
{
    private const string BaseUrl = "https://fapi.binance.com/fapi/v1/klines";

    private readonly HttpClient _http;
    private readonly ILogger<BinancePriceService> _logger;

    public BinancePriceService(HttpClient http, ILogger<BinancePriceService> logger)
    {
        _http = http;
        _logger = logger;
    }

    public async Task<PriceWindow?> GetRecentPriceWindowAsync(string symbol, int minutes, CancellationToken ct = default)
    {
        // "BTCUSDT.P" → "BTCUSDT" (фьючерсный символ Binance без .P)
        var binanceSymbol = symbol.ToUpperInvariant().Replace(".P", "");
        var limit = Math.Clamp(minutes, 1, 60);
        var url = $"{BaseUrl}?symbol={binanceSymbol}&interval=1m&limit={limit}";

        // До 3 попыток: первая может упасть на протухшем pooled-соединении
        // (Binance закрыл idle keep-alive), следующая берёт свежий коннект.
        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    // HTTP 4xx/5xx — не транзиент, ретраить смысла нет
                    _logger.LogWarning("BinancePriceService: {Symbol} HTTP {Status}", binanceSymbol, (int)resp.StatusCode);
                    return null;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

                decimal? min = null, max = null, last = null;

                // klines идут от старой к свежей — last будет close последней свечи
                foreach (var kline in doc.RootElement.EnumerateArray())
                {
                    decimal hi = 0m, lo = 0m, cl = 0m;
                    var i = 0;
                    foreach (var field in kline.EnumerateArray())
                    {
                        if (i == 2) hi = ReadDec(field);
                        else if (i == 3) lo = ReadDec(field);
                        else if (i == 4) { cl = ReadDec(field); break; }
                        i++;
                    }

                    min = min is null ? lo : Math.Min(min.Value, lo);
                    max = max is null ? hi : Math.Max(max.Value, hi);
                    last = cl;
                }

                if (min is null || max is null || last is null) return null;
                return new PriceWindow(min.Value, max.Value, last.Value);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                // Транзиентный сбой (reset / протухшее соединение) — короткая пауза и повтор со свежим коннектом
                _logger.LogDebug(ex, "BinancePriceService: {Symbol} попытка {Attempt} не удалась, повтор", binanceSymbol, attempt);
                await Task.Delay(200 * attempt, ct);
            }
            catch (Exception ex)
            {
                // Все попытки исчерпаны — не критично, вызывающий пропустит цикл, позиция остаётся Open
                _logger.LogWarning(ex, "BinancePriceService: {Symbol} fetch failed после {Attempts} попыток", binanceSymbol, maxAttempts);
                return null;
            }
        }

        return null;
    }

    private static decimal ReadDec(JsonElement e) =>
        e.ValueKind == JsonValueKind.String
            ? decimal.Parse(e.GetString()!, NumberStyles.Any, CultureInfo.InvariantCulture)
            : e.GetDecimal();

    /// <summary>
    /// v3.0: свечи произвольного ТФ для AI-контекста. Тот же ретрай-паттерн,
    /// что и GetRecentPriceWindowAsync: до 3 попыток на транзиентных сбоях.
    /// </summary>
    public async Task<List<Kline>?> GetKlinesAsync(string symbol, string interval, int limit, CancellationToken ct = default)
    {
        var binanceSymbol = symbol.ToUpperInvariant().Replace(".P", "");
        limit = Math.Clamp(limit, 1, 200);
        var url = $"{BaseUrl}?symbol={binanceSymbol}&interval={interval}&limit={limit}";

        const int maxAttempts = 3;
        for (var attempt = 1; attempt <= maxAttempts; attempt++)
        {
            try
            {
                using var resp = await _http.GetAsync(url, ct);
                if (!resp.IsSuccessStatusCode)
                {
                    _logger.LogWarning("BinancePriceService: klines {Symbol} {Interval} HTTP {Status}",
                        binanceSymbol, interval, (int)resp.StatusCode);
                    return null;
                }

                await using var stream = await resp.Content.ReadAsStreamAsync(ct);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct);

                var result = new List<Kline>(limit);
                foreach (var k in doc.RootElement.EnumerateArray())
                {
                    long openMs = 0; decimal o = 0, h = 0, l = 0, c = 0, v = 0;
                    var i = 0;
                    decimal takerBuy = 0m;   // поле [9] ответа Binance
                    foreach (var field in k.EnumerateArray())
                    {
                        switch (i)
                        {
                            case 0: openMs = field.GetInt64(); break;
                            case 1: o = ReadDec(field); break;
                            case 2: h = ReadDec(field); break;
                            case 3: l = ReadDec(field); break;
                            case 4: c = ReadDec(field); break;
                            case 5: v = ReadDec(field); break;
                            case 9: takerBuy = ReadDec(field); break;
                        }
                        if (i++ >= 9) break;   // раньше рвали на 5 — теперь читаем до [9]
                    }
                    // Дельта: takerBuy — то, что купили агрессивно; (v − takerBuy) — что продали.
                    // Дельта = takerBuy − (v − takerBuy) = 2*takerBuy − v.
                    var delta = 2m * takerBuy - v;
                    result.Add(new Kline(
                        DateTimeOffset.FromUnixTimeMilliseconds(openMs).UtcDateTime, o, h, l, c, v, delta));
                }

                return result.Count > 0 ? result : null;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                _logger.LogDebug(ex, "BinancePriceService: klines {Symbol} попытка {Attempt} не удалась, повтор",
                    binanceSymbol, attempt);
                await Task.Delay(200 * attempt, ct);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "BinancePriceService: klines {Symbol} fetch failed после {Attempts} попыток",
                    binanceSymbol, maxAttempts);
                return null;
            }
        }

        return null;
    }
}
