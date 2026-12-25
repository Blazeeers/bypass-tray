using System.Security.Cryptography;
using System.Text;

namespace BypassTray.Application.SingleInstance;

/// <summary>
/// Ключ одного экземпляра на каталог: нормализация пути + SHA256.
/// Один и тот же каталог (с учётом регистра и хвостовых разделителей) даёт один ключ;
/// другой каталог — другой ключ.
/// </summary>
public static class InstanceKey
{
    public static string NormalizeDirectoryPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var full = Path.GetFullPath(path.Trim());
        // Хвостовые разделители не меняют смысл каталога (кроме корня диска).
        while (full.Length > 3 && (full[^1] == '\\' || full[^1] == '/'))
            full = full[..^1];
        return full.ToUpperInvariant();
    }

    public static string Compute(string path)
    {
        var normalized = NormalizeDirectoryPath(path);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized))).ToLowerInvariant();
    }

    public static string MutexName(string path) => "BypassTray." + Compute(path);

    public static string ActivationEventName(string path) => "BypassTray.Activate." + Compute(path);
}