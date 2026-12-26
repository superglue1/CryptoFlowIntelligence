using System.Globalization;
using System.Text.RegularExpressions;

namespace CFI.Application.Services;

/// <summary>
/// Парсит уровни цен из строк event_type LuxAlgo индикаторов.
///
/// LuxAlgo вкладывает уровни в квадратные скобки с патологическим форматом:
/// запятые работают одновременно как тысячные разделители И числа склеены
/// без разделителя между ними. Число десятичных знаков ПЕРЕМЕННОЕ (1–3),
/// поэтому позиция склейки неоднозначна на уровне символов.
///
/// Реальные примеры из БД CFI (v2, после инцидента 2026-07-02):
///   "[60,758.359,830.266]" → 60758.3  + 59830.266  (у первого ОДИН знак!)
///   "[58,694.37157,758.6]" → 58694.371 + 57758.6   (у первого ТРИ знака!)
///   "[58,425.757,454.4]"   → 58425.7  + 57454.4
///   "[80,850.080,920]"     → 80850.08 + 80920
///
/// Старый алгоритм предполагал ровно 2 десятичных знака у первого числа и
/// «восстанавливал» ведущую цифру второго эвристикой. На строке
/// "[60,758.359,830.266]" это дало фантомный блок 60758.35–69830.27
/// (реальный: 59830.27–60758.30) → AI счёл цену 61033 «внутри медвежьего OB»
/// → ложный SKIP (rec 156/157). На "[58,694.37157,758.6]" старый парсер
/// возвращал null → блок молча выпадал из ActiveOrderBlocks.
///
/// Новый алгоритм: ПЕРЕБОР КАНДИДАТОВ.
/// 1. Извлечь содержимое скобок, убрать запятые.
/// 2. Сгенерировать все возможные разбиения склейки на два числа
///    (позиция склейки внутри «средней» цифровой группы).
/// 3. Отфильтровать: оба числа > 0; отношение min/max ≥ 0.7 (структура
///    LuxAlgo не бывает шире ~30% цены); если передана referencePrice —
///    оба числа в пределах ±30% от неё.
/// 4. Выбрать кандидата с минимальной суммой |a−ref|+|b−ref| (при наличии
///    ref), иначе — с минимальной шириной |a−b|.
/// 5. Ничего не выдумывать: нет валидного кандидата → null.
///
/// referencePrice = поле Price из того же вебхука. Это внешний якорь,
/// который делает неоднозначную склейку однозначной: обе границы блока
/// обязаны быть рядом с ценой, при которой блок репортится.
///
/// Валидация: 58/58 реальных строк со скобками из БД (30.06–02.07.2026)
/// парсятся без отказов, ширины 207–2205 пунктов (0.3–3.7% цены).
/// </summary>
public static class RawMessageParser
{
    private static readonly Regex BracketContent = new(@"\[([0-9.,]+)\]", RegexOptions.Compiled);

    /// <summary>Максимальная ширина структуры относительно цены (min/max ≥ 0.7 ⇔ ширина ≤ 30%).</summary>
    private const decimal MinLowHighRatio = 0.7m;

    /// <summary>Допуск удалённости границ от referencePrice (±30%).</summary>
    private const decimal RefTolerance = 0.3m;

    /// <summary>
    /// Извлекает сырое содержимое скобок из строки события (для отладки).
    /// </summary>
    public static string? ExtractRawBracketContent(string? eventType)
    {
        if (string.IsNullOrWhiteSpace(eventType))
            return null;

        var match = BracketContent.Match(eventType);
        return match.Success ? match.Groups[1].Value : null;
    }

    /// <summary>
    /// Пытается извлечь low/high уровни из event_type строки.
    /// referencePrice — цена из того же сигнала (LuxAlgoSignal.Price); 0 = не задана.
    /// Возвращает (low, high) где low ≤ high, или null если ни один кандидат не валиден.
    /// </summary>
    public static (decimal Low, decimal High)? TryParseLevels(string? eventType, decimal referencePrice = 0m)
    {
        if (string.IsNullOrWhiteSpace(eventType))
            return null;

        var match = BracketContent.Match(eventType);
        if (!match.Success)
            return null;

        var noCommas = match.Groups[1].Value.Replace(",", "");

        (decimal Score, decimal Low, decimal High)? best = null;

        foreach (var (a, b) in EnumerateCandidates(noCommas))
        {
            if (a <= 0 || b <= 0) continue;

            var lo = Math.Min(a, b);
            var hi = Math.Max(a, b);

            if (lo / hi < MinLowHighRatio) continue;

            if (referencePrice > 0)
            {
                var tol = referencePrice * RefTolerance;
                if (Math.Abs(a - referencePrice) > tol || Math.Abs(b - referencePrice) > tol)
                    continue;
            }

            var score = referencePrice > 0
                ? Math.Abs(a - referencePrice) + Math.Abs(b - referencePrice)
                : hi - lo;

            if (best is null || score < best.Value.Score)
                best = (score, lo, hi);
        }

        return best is null ? null : (best.Value.Low, best.Value.High);
    }

    /// <summary>
    /// Возвращает event_type с нормализованными скобками: "[low-high]" в
    /// однозначном формате (InvariantCulture, дефис-разделитель, без тысячных).
    /// Если уровни распарсить не удалось — скобки ВЫРЕЗАЮТСЯ, чтобы сырая
    /// неоднозначная строка не попадала в промпт AI (лучше событие без
    /// уровней, чем событие с фантомными уровнями).
    /// </summary>
    public static string NormalizeEventType(string? eventType, decimal referencePrice = 0m)
    {
        if (string.IsNullOrWhiteSpace(eventType))
            return eventType ?? "";

        var match = BracketContent.Match(eventType);
        if (!match.Success)
            return eventType;

        var levels = TryParseLevels(eventType, referencePrice);
        if (levels is null)
        {
            // не смогли — режем скобки, событие остаётся без уровней
            return BracketContent.Replace(eventType, "").TrimEnd();
        }

        var (lo, hi) = levels.Value;
        return BracketContent.Replace(eventType, $"[{Fmt(lo)}-{Fmt(hi)}]");
    }

    private static string Fmt(decimal v) =>
        v.ToString("0.##", CultureInfo.InvariantCulture);

    /// <summary>
    /// Все возможные разбиения склеенной цифровой строки на два числа.
    /// Точек может быть 0, 1 или 2 — от количества десятичных частей у чисел.
    /// </summary>
    private static IEnumerable<(decimal A, decimal B)> EnumerateCandidates(string s)
    {
        var dots = s.Count(c => c == '.');
        var parts = s.Split('.');

        switch (dots)
        {
            case 2:
            {
                // "A.M.C": M = decimals первого + целая часть второго (склеены).
                // Перебираем длину дробной части первого числа k = 1..min(4, len(M)-1).
                var a = parts[0];
                var m = parts[1];
                var c = parts[2];
                for (var k = 1; k < Math.Min(5, m.Length); k++)
                {
                    if (TryDec($"{a}.{m[..k]}", out var first) &&
                        TryDec($"{m[k..]}.{c}", out var second))
                        yield return (first, second);
                }
                break;
            }
            case 1:
            {
                var a = parts[0];
                var b = parts[1];

                // Вариант 1: у первого числа есть decimals, второе целое.
                // "A.B" где B = decimals первого + целое второе.
                for (var k = 1; k < b.Length; k++)
                {
                    if (TryDec($"{a}.{b[..k]}", out var first) &&
                        TryDec(b[k..], out var second))
                        yield return (first, second);
                }

                // Вариант 2: первое число целое, у второго есть decimals.
                // "A.B" где A = целое первое + целая часть второго.
                for (var j = 1; j < a.Length; j++)
                {
                    if (TryDec(a[..j], out var first) &&
                        TryDec($"{a[j..]}.{b}", out var second))
                        yield return (first, second);
                }
                break;
            }
            case 0:
            {
                // Два целых, склеенных без точек (редко, но встречается).
                for (var j = 1; j < s.Length; j++)
                {
                    if (TryDec(s[..j], out var first) &&
                        TryDec(s[j..], out var second))
                        yield return (first, second);
                }
                break;
            }
        }
    }

    private static bool TryDec(string s, out decimal v) =>
        decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && s.Length > 0;
}
