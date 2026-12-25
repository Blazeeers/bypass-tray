using System.Text.RegularExpressions;

namespace BypassTray.Diagnostics.Masking;

/// <summary>
/// Маскирование значений перед показом и записью (инспектор маркеров, экспорт снимка).
/// Стабильные псевдонимы в пределах одного документа: одно и то же исходное значение
/// получает один и тот же псевдоним в рамках Document; между документами псевдонимы не связаны.
/// </summary>
public static partial class SecretMasker
{
    [GeneratedRegex(@"(?i)\b(token|key|secret|password|passwd|authorization|api[_-]?key|bearer)\b\s*[:=]\s*[^\s,;]+")]
    private static partial Regex SecretPairPattern { get; }

    [GeneratedRegex(@"\b[a-zA-Z][\w-]*(?:\.[a-zA-Z][\w-]*)+\b")]
    private static partial Regex DomainPattern { get; }

    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    private static partial Regex Ipv4Pattern { get; }

    [GeneratedRegex(@"\b[A-Za-z0-9+/_=-]{24,}\b")]
    private static partial Regex LongSecretPattern { get; }

    /// <summary>Одиночное значение: пары «секрет=значение» и длинные строки → [секрет].</summary>
    public static string Mask(string value)
    {
        if (string.IsNullOrEmpty(value))
            return value;
        var result = SecretPairPattern.Replace(value, "[секрет]");
        result = LongSecretPattern.Replace(result, "[секрет]");
        return result;
    }

    /// <summary>
    /// Документ-маскер: пути с именем пользователя, домены/URL и IP заменяются
    /// стабильными псевдонимами в пределах файла ([путь-1], [домен-1], [ip-1], [секрет-1]).
    /// </summary>
    public sealed partial class Document
    {
        private readonly Dictionary<string, string> _pseudonyms = new(StringComparer.Ordinal);
        private int _pathCounter;
        private int _domainCounter;
        private int _ipCounter;
        private int _secretCounter;

        // Пробелы внутри пути допустимы (имена пользователей с пробелами):
        // сегменты через одиночный пробел; лишнее маскирование безопасно для отчётов.
        [GeneratedRegex(@"[A-Za-z]:\\[^\s""'<>|]*(?: [^\s""'<>|]*)*")]
        private static partial Regex WindowsPathPattern { get; }

        [GeneratedRegex(@"\\\\[\w.-]+\\[^\s""'<>|]*")]
        private static partial Regex UncPathPattern { get; }

        [GeneratedRegex(@"https?://[^\s""'<>|]+")]
        private static partial Regex UrlPattern { get; }

        [GeneratedRegex(@"tg://[^\s""'<>|]+")]
        private static partial Regex TgLinkPattern { get; }

        public string Mask(string text)
        {
            if (string.IsNullOrEmpty(text))
                return text;

            var result = text;
            result = WindowsPathPattern.Replace(result, m => Pseudonym("путь", ref _pathCounter, m.Value));
            result = UncPathPattern.Replace(result, m => Pseudonym("путь", ref _pathCounter, m.Value));
            result = TgLinkPattern.Replace(result, m => Pseudonym("url", ref _domainCounter, m.Value));
            result = UrlPattern.Replace(result, m => Pseudonym("url", ref _domainCounter, m.Value));
            result = DomainPattern.Replace(result, m => Pseudonym("домен", ref _domainCounter, m.Value));
            result = Ipv4Pattern.Replace(result, m => Pseudonym("ip", ref _ipCounter, m.Value));
            result = SecretPairPattern.Replace(result, m => Pseudonym("секрет", ref _secretCounter, m.Value));
            result = LongSecretPattern.Replace(result, m => Pseudonym("секрет", ref _secretCounter, m.Value));
            return result;
        }

        private string Pseudonym(string kind, ref int counter, string original)
        {
            if (!_pseudonyms.TryGetValue(original, out var name))
            {
                counter++;
                name = $"[{kind}-{counter}]";
                _pseudonyms[original] = name;
            }
            return name;
        }
    }
}