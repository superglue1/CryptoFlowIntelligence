using System.Reflection;
using System.Text.RegularExpressions;

namespace CFI.Application.Services;

/// <summary>
/// v4.0: промпты вынесены из кода в текстовые файлы (Resources/Prompts/*.md),
/// вкомпилированные как embedded resources — тот же механизм, что у
/// luxalgo-reference.md. Правка промпта = правка .md + пересборка, лезть в C#
/// больше не нужно.
///
/// Архитектура: ОДИН ХРЕБЕТ (base.md) с точками вставки, в которые
/// подставляются блоки под конкретную ветку. Так сделано намеренно, вместо
/// нескольких самостоятельных копий документа: общее правило (семантика зон,
/// размещение стопа, формат выхода) живёт в ОДНОМ месте и правится один раз.
/// Копии расходятся — это уже случалось: фикс формирующейся свечи лёг в два
/// файла из трёх.
///
/// Точки вставки в base.md:
///   {{VP}}           — раздел Volume Profile         (_vp.md)
///   {{LEVELS}}       — свинги и хай/лой суток        (_levels.md)
///   {{CANDLES_DATA}} — описание свечей и Atr14       (candle.md / pullback.md)
///   {{STOP_EXTRA}}   — доп. правило размещения стопа (candle.md)
///   {{DOCTRINE}}     — доктрина ветки                (candle.md / pullback.md)
///
/// Блочные файлы разбиты внутри маркерами вида "=== ИМЯ ===".
/// Незаполненные точки вставки заменяются пустой строкой.
/// </summary>
public static class PromptLoader
{
    private static readonly Lazy<Dictionary<string, string>> _files = new(LoadAll);

    /// <summary>Собранный системный промпт + версия для записи в БД.</summary>
    public readonly record struct PromptSet(string Text, string Version);

    // ==================================================================
    // Публичный вход
    // ==================================================================

    /// <summary>
    /// Собирает промпт под стратегию. Порядок проверок важен:
    /// _Pullback ловится ПЕРВЫМ, потому что C_Candle_Pullback — это пулбек,
    /// а не свечная ветка (у него свой контур данных и своя доктрина).
    /// </summary>
    public static PromptSet For(string strategyMode)
    {
        var spine = Get("base.md");

        if (strategyMode.Contains("_Pullback", StringComparison.Ordinal))
        {
            var blocks = Get("pullback.md");
            return new PromptSet(
                Compose(spine,
                    vp: "",
                    levels: "",
                    candlesData: Section(blocks, "CANDLES_DATA"),
                    stopExtra: "",
                    doctrine: Section(blocks, "DOCTRINE")),
                Version(spine, blocks));
        }

        if (strategyMode.Contains("_Candle", StringComparison.Ordinal))
        {
            var blocks = Get("candle.md");
            return new PromptSet(
                Compose(spine,
                    vp: "",                       // свечным ветками VP не подаётся
                    levels: Get("_levels.md"),    // свинги приходят через CandleContextAttacher
                    candlesData: Section(blocks, "CANDLES_DATA"),
                    stopExtra: Section(blocks, "STOP_EXTRA"),
                    doctrine: Section(blocks, "DOCTRINE")),
                Version(spine, blocks));
        }

        // Базовое семейство. Фрагменты подставляются РОВНО тем веткам, которым
        // соответствующие поля реально приходят в контексте (см. таблицу в
        // SignalRouterService / TradeMarketContextBuilder). Описывать в промпте
        // поле, которого у ветки нет, нельзя: модель начинает опираться на то,
        // чего не видит, и оценивает на глаз.
        var isNoBrief = strategyMode.Contains("_NoBrief", StringComparison.Ordinal);
        var hasLevels = strategyMode is "B" or "C";   // AttachLevelsOnlyAsync

        return new PromptSet(
            Compose(spine,
                vp: isNoBrief ? "" : Get("_vp.md"),
                levels: hasLevels ? Get("_levels.md") : "",
                candlesData: "",
                stopExtra: "",
                doctrine: ""),
            Version(spine, null));
    }

    /// <summary>Версия промпта для записи в trade_recommendations.PromptVersion.</summary>
    public static string VersionFor(string strategyMode) => For(strategyMode).Version;

    // ==================================================================
    // Сборка
    // ==================================================================

    private static string Compose(
        string spine, string vp, string levels,
        string candlesData, string stopExtra, string doctrine) =>
        spine
            .Replace("{{VP}}", Trim(vp))
            .Replace("{{LEVELS}}", Trim(levels))
            .Replace("{{CANDLES_DATA}}", Trim(candlesData))
            .Replace("{{STOP_EXTRA}}", Trim(stopExtra))
            .Replace("{{DOCTRINE}}", Trim(doctrine));

    /// <summary>Пустой блок не должен оставлять дыру из пустых строк.</summary>
    private static string Trim(string s) =>
        string.IsNullOrWhiteSpace(s) ? "" : s.TrimEnd() + "\n";

    /// <summary>Секция блочного файла между маркерами "=== ИМЯ ===".</summary>
    private static string Section(string file, string name)
    {
        var m = Regex.Match(
            file,
            $@"^===\s*{Regex.Escape(name)}\s*===\s*$(.*?)(?=^===\s*\w+\s*===\s*$|\z)",
            RegexOptions.Multiline | RegexOptions.Singleline);
        return m.Success ? m.Groups[1].Value.Trim('\r', '\n') : "";
    }

    /// <summary>
    /// Версия для БД. Хребет общий для всех веток, поэтому его правка обязана
    /// сдвинуть версию ВСЕХ веток — иначе после правки base.md статистика по
    /// свечным и пулбек-веткам смажется со старой.
    /// Формат: "v4.1-base", "v4.1-base+candle", "v4.1-base+pullback".
    /// Читается из первой строки файла: &lt;!-- v4.1-base --&gt; / &lt;!-- candle --&gt;
    /// </summary>
    private static string Version(string spine, string? blocks)
    {
        var head = Tag(spine) ?? "unknown";
        var tail = blocks is null ? null : Tag(blocks);
        return tail is null ? head : $"{head}+{tail}";
    }

    private static string? Tag(string file)
    {
        var m = Regex.Match(file, @"<!--\s*([^\s>]+)\s*-->");
        return m.Success ? m.Groups[1].Value : null;
    }

    // ==================================================================
    // Чтение embedded resources
    // ==================================================================

    private static string Get(string fileName) =>
        _files.Value.TryGetValue(fileName, out var text)
            ? text
            : throw new InvalidOperationException(
                $"Промпт '{fileName}' не найден среди embedded resources. " +
                $"Проверь, что CFI.Application.csproj содержит " +
                $"<EmbeddedResource Include=\"Resources\\Prompts\\*.md\" />. " +
                $"Загружено: {string.Join(", ", _files.Value.Keys)}");

    private static Dictionary<string, string> LoadAll()
    {
        var asm = Assembly.GetExecutingAssembly();
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in asm.GetManifestResourceNames())
        {
            // "CFI.Application.Resources.Prompts.base.md" → "base.md"
            const string marker = ".Resources.Prompts.";
            var i = name.IndexOf(marker, StringComparison.Ordinal);
            if (i < 0) continue;

            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream);

            result[name[(i + marker.Length)..]] = reader.ReadToEnd();
        }

        return result;
    }
}
