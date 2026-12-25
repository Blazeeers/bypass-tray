using System.Text.RegularExpressions;

namespace BypassTray.Diagnostics.Masking;

/// <summary>
/// Обезличивание текста ошибки перед копированием и журналом:
/// убирает пути, домены и секреты (токены/ключи/длинные строки).
/// </summary>
public static partial class ErrorMasker
{
    [GeneratedRegex(@"[A-Za-z]:\\[^\s""'<>|]*")]
    private static partial Regex WindowsPathPattern { get; }

    [GeneratedRegex(@"\\\\[\w.-]+\\[^\s""'<>|]*")]
    private static partial Regex UncPathPattern { get; }

    [GeneratedRegex(@"(?i)\b(token|key|secret|password|passwd|authorization|api[_-]?key)\b\s*[:=]\s*[^\s,;]+")]
    private static partial Regex SecretPairPattern { get; }

    [GeneratedRegex(@"\b[a-zA-Z][\w-]*(?:\.[a-zA-Z][\w-]*)+\b")]
    private static partial Regex DomainPattern { get; }

    [GeneratedRegex(@"\b[A-Za-z0-9+/_=-]{24,}\b")]
    private static partial Regex LongSecretPattern { get; }

    public static string Mask(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return string.Empty;

        var result = value;
        result = WindowsPathPattern.Replace(result, "[путь]");
        result = UncPathPattern.Replace(result, "[путь]");
        result = SecretPairPattern.Replace(result, "[секрет]");
        result = DomainPattern.Replace(result, "[домен]");
        result = LongSecretPattern.Replace(result, "[секрет]");
        return result;
    }
}