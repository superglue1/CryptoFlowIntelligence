using CFI.Application.Abstractions;
using CFI.Application.Models;
using CFI.Domain.Entities;
using CFI.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CFI.Api.Services;

/// <summary>
/// v3.5: сверка структур с первоисточником (ценой) на каждом ЗАКРЫТОМ баре.
///
/// Зачем: постмортем блока 402 (4h bullish 63650–64183) показал две дыры
/// event-driven зеркала LuxAlgo:
///   1) PAC молча вытесняет старые OB без mitigation-вебхука (лента жива, события нет);
///   2) вебхуки теряются в простоях ngrok/рестартов (дыра 20ч 29–30 июня по heartbeat).
/// Любое из этого оставляет в order_blocks зомби, которые попадают в контекст AI.
/// Плюс имбаланс-события PAC не несут границ вовсе → FVG-зоны AI не видел никогда
/// (вход 16 июля: шорт маркетом прямо над неизвестным системе 4h bullish FVG).
///
/// Что делает, раз в минуту, по каждому (symbol, tf) при обнаружении нового
/// закрытого бара:
///   A. Инвалидация OB по цене: активный блок, у которого после рождения было
///      закрытие за ДАЛЬНЕЙ кромкой (bullish: close &lt; Low; bearish: close &gt; High),
///      получает State="invalidated" (отдельно от "mitigated" — в статистике видно,
///      погашен ли блок событием LuxAlgo или вычищен сверкой).
///   B. FVG: детекция новых зон по трёхсвечной формации из klines, ведение
///      TestCount, гашение по закрытию (Mitigation Method = "Цена закрытия",
///      как выставлено в PAC). Всё детерминированно из свечей — от вебхуков
///      не зависит вообще.
///
/// Первый цикл после старта — глубокий (DeepBars баров): бэкфилл FVG и разовая
/// чистка исторических зомби. Дальше — лёгкие инкрементальные проходы.
/// Формирующийся бар ВСЕГДА отбрасывается (урок SOL 230/233).
/// </summary>
public sealed class StructureMaintenanceService : BackgroundService, IImbalanceStore
{
    // -- конфигурация -----------------------------------------------------
    private static readonly string[] Symbols = { "BTCUSDT.P", "ETHUSDT.P", "SOLUSDT.P" };
    private static readonly string[] Tfs = { "60", "240", "1D" };
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(60);

    private const int DeepBars = 1000;       // стартовый бэкфилл/чистка (1h ≈ 41 день, 4h ≈ 166 дней)
    private const int IncrementalBars = 60;  // рабочий проход
    // Порог ширины: FVG уже 15% ATR14 считаем шумом и не создаём.
    // Замер с нулём (диагностика расхождения с PAC) завершён — он дал только
    // мусорные зоны шириной в единицы пунктов. Хуже того, такие зоны, будучи
    // самыми свежими, вытесняли значимые из ActiveFairValueGaps: в контекст
    // модели уходят 5 ПОСЛЕДНИХ по CreatedAt. Возвращено рабочее значение.
    private const decimal MinWidthAtrShare = 0.15m;
    private const decimal OverlapShare = 0.5m;      // матчинг зон: как в OrderBlockTracker
    private const decimal EdgeTolerance = 0.003m;

    private readonly IServiceProvider _sp;
    private readonly ILogger<StructureMaintenanceService> _logger;

    // последний обработанный закрытый бар по (symbol, tf)
    private readonly Dictionary<(string, string), DateTime> _lastProcessed = new();
    private bool _deepPassDone;

    public StructureMaintenanceService(IServiceProvider sp, ILogger<StructureMaintenanceService> logger)
    {
        _sp = sp;
        _logger = logger;
    }

    // ======================================================================
    // Цикл
    // ======================================================================
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("StructureMaintenance: старт (символы: {S}, ТФ: {T})",
            string.Join(",", Symbols), string.Join(",", Tfs));

        while (!stoppingToken.IsCancellationRequested)
        {
            try { await RunCycleAsync(stoppingToken); }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                _logger.LogError(ex, "StructureMaintenance: цикл упал, продолжаем");
            }

            try { await Task.Delay(PollInterval, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }

    private async Task RunCycleAsync(CancellationToken ct)
    {
        using var scope = _sp.CreateScope();
        var price = scope.ServiceProvider.GetRequiredService<IBinancePriceService>();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var deep = !_deepPassDone;

        foreach (var symbol in Symbols)
        foreach (var tf in Tfs)
        {
            ct.ThrowIfCancellationRequested();

            var interval = TfToInterval(tf);
            var limit = deep ? DeepBars : IncrementalBars;

            // GetKlinesAsync сам обрезает ".P" — передаём символ как есть.
            var klines = await price.GetKlinesAsync(symbol, interval, limit, ct);
            if (klines is null || klines.Count < 4) continue;

            // ТОЛЬКО закрытые бары: последний элемент — формирующийся, отбрасываем.
            var closed = klines.Take(klines.Count - 1).ToList();
            var lastBar = closed[^1].OpenTimeUtc;

            if (!deep &&
                _lastProcessed.TryGetValue((symbol, tf), out var seen) &&
                seen >= lastBar)
            {
                continue; // новых закрытых баров нет
            }

            // v3.7: шаги изолированы. Раньше один throw уносил весь цикл, и до
            // остальных восьми пар символ/ТФ очередь просто не доходила.
            // ChangeTracker.Clear() обязателен: без него сломанный Add остаётся
            // в контексте и роняет все последующие SaveChanges в том же скоупе.
            foreach (var (name, step) in new (string, Func<Task>)[]
            {
                ("zombie", () => InvalidateZombieOrderBlocksAsync(db, symbol, tf, closed, ct)),
                ("obtest", () => TrackOrderBlockTestsAsync(db, symbol, tf, closed, ct)),
                ("fvg",    () => ReconcileFvgAsync(db, symbol, tf, closed, ct)),
            })
            {
                try { await step(); }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "StructureMaintenance: шаг {Step} упал на {Sym}/{Tf}", name, symbol, tf);
                    db.ChangeTracker.Clear();
                }
            }

            _lastProcessed[(symbol, tf)] = lastBar;
        }

        if (deep)
        {
            _deepPassDone = true;
            _logger.LogInformation("StructureMaintenance: глубокий проход завершён");
        }
    }

    // ======================================================================
    // A. Инвалидация OB по цене
    // ======================================================================
    private async Task InvalidateZombieOrderBlocksAsync(
        CfiDbContext db, string symbol, string tf, List<Kline> closed, CancellationToken ct)
    {
        // ТОЛЬКО active. Брейкеры сюда попадать НЕ должны: брейкером блок
        // становится именно потому, что цена закрылась за его дальней кромкой.
        // Если оставить их в выборке, проверка ниже найдёт тот же самый бар
        // пробоя и тут же поставит "invalidated" — брейкер умрёт на первом же
        // проходе сервиса, не дожив до контекста.
        // Срок жизни брейкера считается отдельно, в OrderBlockTrackerService
        // (BreakerTtlHours), а его провал ловится ниже по обратной кромке.
        var alive = await db.Set<OrderBlock>()
            .Where(b => b.Symbol == symbol && b.Tf == tf && b.State == "active")
            .ToListAsync(ct);

        // Брейкеры проверяем отдельно и по ОБРАТНОЙ кромке: медвежий брейкер
        // работает поддержкой снизу, значит он провален закрытием ниже своего
        // Low; бычий брейкер — сопротивление сверху, провален закрытием выше High.
        var breakers = await db.Set<OrderBlock>()
            .Where(b => b.Symbol == symbol && b.Tf == tf && b.State == "breaker")
            .ToListAsync(ct);

        var brokenBreakers = 0;
        foreach (var b in breakers)
        {
            foreach (var k in closed)
            {
                if (b.MitigatedAt is null || k.OpenTimeUtc <= b.MitigatedAt) continue;

                var failed = b.Direction == "bearish" ? k.Close < b.Low
                                                     : k.Close > b.High;
                if (!failed) continue;

                b.State = "invalidated";
                b.LastEventAt = k.OpenTimeUtc;
                brokenBreakers++;
                _logger.LogInformation(
                    "StructureMaintenance: breaker #{Id} {Sym} {Tf} {Dir} [{Lo}-{Hi}] не удержал " +
                    "(close {Close} за обратной кромкой, бар {Bar:yyyy-MM-dd HH:mm})",
                    b.Id, symbol, tf, b.Direction, b.Low, b.High, k.Close, k.OpenTimeUtc);
                break;
            }
        }
        if (brokenBreakers > 0) await db.SaveChangesAsync(ct);

        if (alive.Count == 0) return;

        var killed = 0;
        foreach (var b in alive)
        {
            // Бары строго ПОСЛЕ рождения блока (сам бар рождения блок ломать не может).
            foreach (var k in closed)
            {
                if (k.OpenTimeUtc <= b.CreatedAt) continue;

                var broken = b.Direction == "bullish" ? k.Close < b.Low
                                                      : k.Close > b.High;
                if (!broken) continue;

                // Условие ровно то же, что у митигации в PAC: закрытие за дальней
                // кромкой. Значит и результат должен быть тот же — блок не умирает,
                // а переворачивается в breaker. Иначе получалась гонка: кто из двух
                // сервисов увидит бар первым, тот и решит судьбу блока, и половина
                // пробоев теряла бы роль поддержки/сопротивления.
                b.State = "breaker";
                b.MitigatedAt = k.OpenTimeUtc;
                b.LastEventAt = k.OpenTimeUtc;
                killed++;
                _logger.LogInformation(
                    "StructureMaintenance: OB #{Id} {Sym} {Tf} {Dir} [{Lo}-{Hi}] пробит по цене → breaker " +
                    "(close {Close} за кромкой, бар {Bar:yyyy-MM-dd HH:mm})",
                    b.Id, symbol, tf, b.Direction, b.Low, b.High, k.Close, k.OpenTimeUtc);
                break;
            }
        }

        if (killed > 0) await db.SaveChangesAsync(ct);   // killed = переведено в breaker
    }

    // ======================================================================
    // A2. Тесты OB по цене (v3.6)
    // ======================================================================
    // Постмортем блока 464 (17.07): 4h-бар 12:00 проколол блок фитилём до
    // 62505 (109$ вглубь) и закрылся снаружи — LuxAlgo событие не прислал,
    // TestCount остался занижен, а промпт верит "untested = сильнейший".
    // Событийный счёт ловит только то, что LuxAlgo счёл нужным отправить;
    // фитильные тесты (съёмы ликвидности — самые информативные) он молчит.
    // Здесь — детерминированный счёт по свечам, как уже сделано для FVG.
    // Дедуп с событийным контуром — водяной знак LastEventAt (симметричный
    // guard добавлен в OrderBlockTrackerService): бар учитывается ровно одним
    // из контуров, кто первый успел.
    private async Task TrackOrderBlockTestsAsync(
        CfiDbContext db, string symbol, string tf, List<Kline> closed, CancellationToken ct)
    {
        var alive = await db.Set<OrderBlock>()
            .Where(b => b.Symbol == symbol && b.Tf == tf && b.State == "active")
            .ToListAsync(ct);
        if (alive.Count == 0) return;

        var dirty = false;
        foreach (var b in alive)
        {
            // Семантика как у LuxAlgo: вход в зону снаружи = тест (TestCount++),
            // продолжение внутри на следующем баре = принятие (HoursInside++).
            // prevInside отслеживаем и по уже учтённым барам — иначе не отличить
            // «вошёл» от «сидит внутри» на границе водяного знака.
            var prevInside = false;
            var prevKnown = false;

            foreach (var k in closed)
            {
                if (k.OpenTimeUtc <= b.CreatedAt) continue;

                var inside = k.Low <= b.High && k.High >= b.Low;

                if (k.OpenTimeUtc <= b.LastEventAt)
                {
                    prevInside = inside; prevKnown = true;
                    continue; // бар уже учтён (событием или прошлым проходом)
                }

                if (inside)
                {
                    if (prevKnown && prevInside) b.HoursInside++;
                    else b.TestCount++;
                    b.LastEventAt = k.OpenTimeUtc;
                    dirty = true;
                    _logger.LogInformation(
                        "StructureMaintenance: OB #{Id} {Sym} {Tf} [{Lo}-{Hi}] тест по цене " +
                        "(бар {Bar:MM-dd HH:mm} L={L} H={H}, TestCount={Tc}, HoursInside={Hi2})",
                        b.Id, symbol, tf, b.Low, b.High, k.OpenTimeUtc, k.Low, k.High,
                        b.TestCount, b.HoursInside);
                }

                prevInside = inside; prevKnown = true;
            }
        }

        if (dirty) await db.SaveChangesAsync(ct);
    }

    // ======================================================================
    // B. FVG: детекция + жизненный цикл
    // ======================================================================
    private async Task ReconcileFvgAsync(
        CfiDbContext db, string symbol, string tf, List<Kline> closed, CancellationToken ct)
    {
        var atr = Atr14(closed);
        if (atr <= 0) return;
        var minWidth = atr * MinWidthAtrShare;

        var known = await db.Set<ImbalanceZone>()
            .Where(z => z.Symbol == symbol && z.Tf == tf)
            .ToListAsync(ct);
        var aliveKnown = known.Where(z => z.State == "active").ToList();

        var dirty = false;

        // --- 1. Детекция: трёхсвечные формации в окне -----------------------
        for (var i = 2; i < closed.Count; i++)
        {
            var c1 = closed[i - 2];
            var c2 = closed[i - 1];
            var c3 = closed[i];

            (string dir, decimal lo, decimal hi)? gap = null;
            if (c3.Low > c1.High) gap = ("bullish", c1.High, c3.Low);
            else if (c3.High < c1.Low) gap = ("bearish", c3.High, c1.Low);
            if (gap is null) continue;

            var (dir, lo, hi) = gap.Value;
            if (hi - lo < minWidth) continue;

            // Уже знаем эту зону? Матчинг перекрытием — как у блоков.
            // Сравниваем ТОЛЬКО с живыми: погашенная зона не должна блокировать
            // создание новой на том же уровне. Цена регулярно возвращается в
            // отработанную область и оставляет там свежий трёхсвечный гэп —
            // это новое событие, а не воскрешение старого. Раньше здесь стоял
            // known (все зоны, включая mitigated/invalidated), из-за чего 45
            // мёртвых зон блокировали свои уровни, и PAC слал within-события
            // по гэпам, которых не было в таблице.
            // v3.7: матчинг по ИДЕНТИЧНОСТИ ФОРМАЦИИ, а не по перекрытию.
            // Ключ (Direction + CreatedAt) совпадает с уникальным индексом
            // ux_imbalances_formation, поэтому сверка идёт по ВСЕМ состояниям
            // (known), а не только по живым. Старый вариант сверялся с
            // aliveKnown: погашенная зона в список не попадала, пересоздавалась
            // с тем же CreatedAt и ловила 23505 — SaveChangesAsync падал,
            // весь цикл умирал на первой паре, FVG не писались с 09.08.
            // Эвристика перекрытия для гэпов не нужна: кромки считаются
            // детерминированно из свечей и дрожать не могут.
            if (known.Any(z => z.Direction == dir && z.CreatedAt == c2.OpenTimeUtc)) continue;

            var zone = new ImbalanceZone
            {
                Symbol = symbol, Tf = tf, Direction = dir,
                Low = lo, High = hi,
                State = "active",
                CreatedAt = c2.OpenTimeUtc,
                // Жизненный цикл стартует ПОСЛЕ c3: сама формация (в т.ч. c3,
                // чей low/high и образует кромку) тестом зоны не считается.
                LastEventAt = c3.OpenTimeUtc
            };
            db.Set<ImbalanceZone>().Add(zone);
            known.Add(zone);
            aliveKnown.Add(zone);
            dirty = true;
        }

        // --- 2. Жизненный цикл живых зон: тесты и гашение по закрытию -------
        foreach (var z in aliveKnown)
        {
            foreach (var k in closed)
            {
                if (k.OpenTimeUtc <= z.LastEventAt) continue;

                // Mitigation Method = "Цена закрытия" (настройка PAC):
                // bullish FVG заполнен, когда бар ЗАКРЫЛСЯ ниже нижней кромки.
                var filled = z.Direction == "bullish" ? k.Close < z.Low
                                                      : k.Close > z.High;
                if (filled)
                {
                    z.State = "mitigated";
                    z.MitigatedAt = k.OpenTimeUtc;
                    z.LastEventAt = k.OpenTimeUtc;
                    dirty = true;
                    break;
                }

                // Тест: бар зацепил зону (перекрытие диапазонов).
                if (k.Low <= z.High && k.High >= z.Low)
                {
                    z.TestCount++;
                    z.LastEventAt = k.OpenTimeUtc;
                    dirty = true;
                }
            }
        }

        if (dirty) await db.SaveChangesAsync(ct);
    }

    // ======================================================================
    // IImbalanceStore — чтение для AI-контекста
    // ======================================================================
    public async Task<List<ActiveStructuralElement>> GetActiveAsync(
        string symbol, IReadOnlyCollection<string> tfs,
        int maxPerDirection = 5, CancellationToken ct = default)
    {
        using var scope = _sp.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<CfiDbContext>();

        var rows = await db.Set<ImbalanceZone>()
            .Where(z => z.Symbol == symbol && tfs.Contains(z.Tf) && z.State == "active")
            .OrderByDescending(z => z.CreatedAt)
            .ToListAsync(ct);

        var result = new List<ActiveStructuralElement>();
        foreach (var dir in new[] { "bullish", "bearish" })
        {
            result.AddRange(rows
                .Where(z => z.Direction == dir)
                .Take(maxPerDirection)
                .Select(z => new ActiveStructuralElement(
                    Type: $"{dir}_fvg",
                    Low: z.Low,
                    High: z.High,
                    CreatedAt: z.CreatedAt,
                    State: z.TestCount == 0 ? "untested" : $"tested_x{z.TestCount}",
                    TestCount: z.TestCount,
                    HoursInside: 0)));
        }
        return result;
    }

    // ======================================================================
    // Утилиты
    // ======================================================================
    private static ImbalanceZone? FindMatch(
        List<ImbalanceZone> zones, string dir, decimal lo, decimal hi)
    {
        foreach (var z in zones)
        {
            if (z.Direction != dir) continue;

            var overlap = Math.Min(z.High, hi) - Math.Max(z.Low, lo);
            var minW = Math.Min(z.High - z.Low, hi - lo);

            var byOverlap = minW > 0 && overlap / minW > OverlapShare;
            var byEdges = lo > 0 && hi > 0
                       && Math.Abs(z.Low - lo) / lo < EdgeTolerance
                       && Math.Abs(z.High - hi) / hi < EdgeTolerance;

            if (byOverlap || byEdges) return z;
        }
        return null;
    }

    private static decimal Atr14(List<Kline> closed)
    {
        if (closed.Count < 15) return 0m;
        var trs = new List<decimal>();
        for (var i = closed.Count - 14; i < closed.Count; i++)
        {
            var k = closed[i];
            var prevClose = closed[i - 1].Close;
            var tr = Math.Max(k.High - k.Low,
                     Math.Max(Math.Abs(k.High - prevClose), Math.Abs(k.Low - prevClose)));
            trs.Add(tr);
        }
        return trs.Average();
    }

    private static string TfToInterval(string tf) => tf switch
    {
        "60" => "1h",
        "240" => "4h",
        "1D" => "1d",
        _ => "1h"
    };
}
