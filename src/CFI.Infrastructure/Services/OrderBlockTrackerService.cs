using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Application.Services;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CFI.Infrastructure.Services;

/// <summary>
/// Ведёт материализованное состояние order-блоков (таблица order_blocks).
///
/// Логика матчинга портирована из ретро-симулятора, провалидированного на
/// двух месяцах реальной ленты BTCUSDT.P (07.05–10.07.2026):
/// блоки считаются ОДНИМ блоком, если их диапазоны перекрываются более чем
/// на 50% меньшей ширины, ЛИБО обе границы совпадают в пределах 0.3%.
/// Это закрывает баг "воскресших" mitigated-блоков, когда точные границы
/// в событиях гуляли из-за джиттера LuxAlgo/парсинга.
///
/// Жизненный цикл:
///   "new {dir} order block [..]"        → create (или обновить границы существующего)
///   "{dir} block entered [..]"          → TestCount++ (усыновляем блок, если не видели рождения)
///   "within {dir} block [..]"           → HoursInside++, LastEventAt (усыновляем, если не видели)
///   "{dir} order block mitigated [..]"  → State=mitigated (mitigated НЕ создаёт блок)
///   "* breaker *"                       → State=breaker (блок перевернулся, остаётся в контексте)
/// </summary>
public sealed class OrderBlockTrackerService : IOrderBlockTracker, IOrderBlockStore
{
    private const decimal OverlapShare = 0.5m;   // перекрытие > 50% меньшей ширины = тот же блок
    private const decimal EdgeTolerance = 0.003m; // или обе кромки в пределах 0.3%

    /// <summary>
    /// Сколько часов пробитый блок остаётся в контексте как breaker.
    /// 72ч ≈ трое суток: на 1h это 72 бара, на 4h — 18, на 1D — 3.
    /// Дальше зона считается отработанной и из выдачи уходит,
    /// но в таблице остаётся для аудита.
    /// </summary>
    private const int BreakerTtlHours = 72;

    private readonly CfiDbContext _db;
    private readonly ILogger<OrderBlockTrackerService> _logger;

    public OrderBlockTrackerService(CfiDbContext db, ILogger<OrderBlockTrackerService> logger)
    {
        _db = db;
        _logger = logger;
    }

    // ------------------------------------------------------------------
    // IOrderBlockTracker
    // ------------------------------------------------------------------

    public async Task ApplyAsync(LuxAlgoSignal signal, CancellationToken ct = default)
    {
        if (!IsOrderBlockEvent(signal)) return;

        var levels = RawMessageParser.TryParseLevels(signal.EventType, signal.Price);
        if (levels is null) return;

        var direction = signal.EventType.Contains("bullish", StringComparison.OrdinalIgnoreCase)
            ? "bullish"
            : signal.EventType.Contains("bearish", StringComparison.OrdinalIgnoreCase)
                ? "bearish" : null;
        if (direction is null) return;

        // Кандидаты на матчинг: живые блоки того же symbol+tf+direction.
        // Их единицы — грузим в память и матчим там (перекрытие в SQL громоздко).
        var candidates = await _db.Set<OrderBlock>()
            .Where(b => b.Symbol == signal.Symbol
                     && b.Tf == signal.Tf
                     && b.Direction == direction
                     // Для МАТЧИНГА берём всех живых без ограничения по сроку:
                     // старый брейкер всё равно должен узнаваться, чтобы новое
                     // событие обновило его, а не создало дубль. Потолок по
                     // времени применяется только в GetActiveAsync (выдача в контекст).
                     && (b.State == "active" || b.State == "breaker"))
            .ToListAsync(ct);

        Apply(candidates, signal, direction, levels.Value.Low, levels.Value.High,
              adopt: newBlock => _db.Set<OrderBlock>().Add(newBlock));

        await _db.SaveChangesAsync(ct);
    }

    public async Task<int> RebuildAsync(string? symbol = null, CancellationToken ct = default)
    {
        // 1. Снести текущее состояние
        var toDelete = _db.Set<OrderBlock>().AsQueryable();
        if (symbol is not null) toDelete = toDelete.Where(b => b.Symbol == symbol);
        await toDelete.ExecuteDeleteAsync(ct);

        // 2. Реплей всей истории luxalgo_signals в порядке поступления.
        //    В памяти: событий-блоков за 2 месяца ~200 штук на symbol+tf, это дёшево.
        var filtered = _db.LuxAlgoSignals
            .Where(s => s.Indicator == "PAC"
                     && s.EventType.Contains("block")
                     && !s.EventType.Contains("imbalance")
                     && !s.EventType.Contains("broadening"));
        if (symbol is not null)
            filtered = filtered.Where(s => s.Symbol == symbol);

        var events = await filtered
            .OrderBy(s => s.BarTime).ThenBy(s => s.Id)
            .ToListAsync(ct);

        // Состояние в памяти по (symbol, tf, direction)
        var state = new Dictionary<(string, string, string), List<OrderBlock>>();

        foreach (var s in events)
        {
            ct.ThrowIfCancellationRequested();
            if (!IsOrderBlockEvent(s)) continue;

            var levels = RawMessageParser.TryParseLevels(s.EventType, s.Price);
            if (levels is null) continue;

            var direction = s.EventType.Contains("bullish", StringComparison.OrdinalIgnoreCase)
                ? "bullish"
                : s.EventType.Contains("bearish", StringComparison.OrdinalIgnoreCase)
                    ? "bearish" : null;
            if (direction is null) continue;

            var key = (s.Symbol, s.Tf, direction);
            if (!state.TryGetValue(key, out var list))
                state[key] = list = new List<OrderBlock>();

            var alive = list.Where(b => b.State is "active" or "breaker").ToList();
            Apply(alive, s, direction, levels.Value.Low, levels.Value.High,
                  adopt: nb => list.Add(nb));
        }

        var all = state.Values.SelectMany(x => x).ToList();
        _db.Set<OrderBlock>().AddRange(all);
        await _db.SaveChangesAsync(ct);

        var aliveCount = all.Count(b => b.State is "active" or "breaker");
        _logger.LogInformation(
            "OrderBlockTracker: rebuild complete. {Total} blocks total, {Alive} alive (symbol={Symbol})",
            all.Count, aliveCount, symbol ?? "ALL");
        return aliveCount;
    }

    // ------------------------------------------------------------------
    // Общая логика применения события (используется и live, и rebuild)
    // ------------------------------------------------------------------

    private void Apply(
        List<OrderBlock> aliveCandidates, LuxAlgoSignal signal,
        string direction, decimal low, decimal high, Action<OrderBlock> adopt)
    {
        var et = signal.EventType.ToLowerInvariant();
        var match = FindMatch(aliveCandidates, low, high);

        if (et.Contains("mitigated"))
        {
            if (match is not null)
            {
                // Митигация блока = закрытие бара за его дальней кромкой, то есть
                // ПРОБОЙ. Пробитый блок не умирает, он МЕНЯЕТ РОЛЬ: медвежий,
                // пробитый вверх, работает поддержкой; бычий, пробитый вниз —
                // сопротивлением. Это breaker.
                //
                // Раньше здесь стоял State="mitigated", и блок выпадал из
                // GetActiveAsync (строки 65 и 275 берут только active|breaker).
                // Модель узнавала о пробое только из строки события в ленте,
                // без кромок — и потому не могла на него опереться: решение
                // B_NoBrief #427 (09.08.2026) прочитало пробой блока
                // 64985.3-65163 верно, но зоной отката взяло другой объект,
                // потому что у этого не было полей Low/High в контексте.
                //
                // Ветка ниже (et.Contains("breaker")) мертва: LuxAlgo слово
                // "breaker" в алертах не шлёт — Show Breakers выключен в
                // настройках PAC. Проверено на 400+ событиях за 3 месяца.
                match.State = "breaker";
                match.MitigatedAt = signal.BarTime;
                match.LastEventAt = signal.BarTime;
            }
            // mitigated без известного блока — НЕ создаём: рождение мы пропустили,
            // а без CreatedAt и TestCount карточка бесполезна.
            return;
        }

        if (et.Contains("breaker"))
        {
            if (match is not null)
            {
                match.State = "breaker";
                match.LastEventAt = signal.BarTime;
            }
            return;
        }

        if (et.Contains("new") && et.Contains("order block"))
        {
            if (match is not null)
            {
                // LuxAlgo уточнил границы того же блока
                match.Low = low; match.High = high;
                match.LastEventAt = signal.BarTime;
            }
            else
            {
                adopt(NewBlock(signal, direction, low, high));
            }
            return;
        }

        if (et.Contains("entered"))
        {
            if (match is not null)
            {
                // v3.6: бар мог быть уже учтён ценовым проходом StructureMaintenance
                // (или более ранним событием) — водяной знак LastEventAt защищает
                // от двойного счёта. Кто первый обработал бар, тот и посчитал.
                if (signal.BarTime > match.LastEventAt)
                {
                    match.TestCount++;
                    match.LastEventAt = signal.BarTime;
                }
            }
            else
            {
                // Блок родился до начала нашей истории — усыновляем.
                var nb = NewBlock(signal, direction, low, high);
                nb.TestCount = 1;
                adopt(nb);
            }
            return;
        }

        if (et.Contains("within"))
        {
            if (match is not null)
            {
                if (signal.BarTime > match.LastEventAt)
                {
                    match.HoursInside++;
                    match.LastEventAt = signal.BarTime;
                }
            }
            else
            {
                var nb = NewBlock(signal, direction, low, high);
                nb.HoursInside = 1;
                adopt(nb);
            }
        }
    }

    private static OrderBlock NewBlock(LuxAlgoSignal s, string direction, decimal low, decimal high) => new()
    {
        Symbol = s.Symbol,
        Tf = s.Tf,
        Direction = direction,
        Low = low,
        High = high,
        State = "active",
        CreatedAt = s.BarTime,
        LastEventAt = s.BarTime,
        SourceSignalId = s.Id
    };

    private static OrderBlock? FindMatch(List<OrderBlock> alive, decimal low, decimal high)
    {
        foreach (var b in alive)
        {
            var overlap = Math.Min(b.High, high) - Math.Max(b.Low, low);
            var minWidth = Math.Min(b.High - b.Low, high - low);

            var byOverlap = minWidth > 0 && overlap / minWidth > OverlapShare;
            var byEdges = Math.Abs(b.Low - low) / low < EdgeTolerance
                       && Math.Abs(b.High - high) / high < EdgeTolerance;

            if (byOverlap || byEdges) return b;
        }
        return null;
    }

    private static bool IsOrderBlockEvent(LuxAlgoSignal s)
    {
        if (s.Indicator != "PAC") return false;
        var et = s.EventType.ToLowerInvariant();
        if (et.Contains("imbalance") || et.Contains("broadening")) return false;
        return et.Contains("order block")
            || et.Contains("block entered")
            || et.Contains("within bullish block")
            || et.Contains("within bearish block")
            || et.Contains("block mitigated");
    }

    // ------------------------------------------------------------------
    // IOrderBlockStore — чтение для AI-контекста
    // ------------------------------------------------------------------

    public async Task<List<ActiveStructuralElement>> GetActiveAsync(
        string symbol, IReadOnlyCollection<string> tfs,
        int maxPerDirection = 5, CancellationToken ct = default)
    {
        // Брейкер живёт не вечно. Пробитая зона работает поддержкой/сопротивлением
        // ограниченное время: чем дальше цена ушла, тем меньше там осталось заявок.
        // Без потолка накопится кладбище, как было с FVG (5259 дублей).
        var breakerFloor = DateTime.UtcNow.AddHours(-BreakerTtlHours);
        var rows = await _db.Set<OrderBlock>()
            .Where(b => b.Symbol == symbol
                     && tfs.Contains(b.Tf)
                     && (b.State == "active"
                      || (b.State == "breaker" && b.MitigatedAt >= breakerFloor)))
            .OrderByDescending(b => b.CreatedAt)
            .ToListAsync(ct);

        var result = new List<ActiveStructuralElement>();
        foreach (var dir in new[] { "bullish", "bearish" })
        {
            result.AddRange(rows
                .Where(b => b.Direction == dir)
                .Take(maxPerDirection)
                .Select(b => new ActiveStructuralElement(
                    Type: $"{dir}_ob",
                    Low: b.Low,
                    High: b.High,
                    CreatedAt: b.CreatedAt,
                    State: b.State == "breaker" ? "breaker"
                         : b.TestCount == 0 ? "untested"
                         : $"tested_x{b.TestCount}",
                    TestCount: b.TestCount,
                    HoursInside: b.HoursInside)));
        }
        return result;
    }
}
