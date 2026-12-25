using Microsoft.Win32;
using BypassTray.Application.Components;

namespace BypassTray.App;

/// <summary>Чтение ключей Uninstall (HKLM/HKCU, включая WOW6432Node) для поиска компонентов.</summary>
public sealed class RegistryUninstallReader : IUninstallRegistryReader
{
    public IReadOnlyList<UninstallEntry> Read()
    {
        var result = new List<UninstallEntry>();
        foreach (var hive in new[] { RegistryHive.LocalMachine, RegistryHive.CurrentUser })
        {
            foreach (var path in new[]
                     {
                         @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
                         @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
                     })
            {
                try
                {
                    using var key = hive == RegistryHive.LocalMachine
                        ? Registry.LocalMachine.OpenSubKey(path)
                        : Registry.CurrentUser.OpenSubKey(path);
                    if (key is null)
                        continue;
                    foreach (var subName in key.GetSubKeyNames())
                    {
                        try
                        {
                            using var sub = key.OpenSubKey(subName);
                            if (sub is null)
                                continue;
                            var displayName = sub.GetValue("DisplayName") as string;
                            if (string.IsNullOrWhiteSpace(displayName))
                                continue;
                            result.Add(new UninstallEntry(
                                displayName,
                                sub.GetValue("InstallLocation") as string,
                                sub.GetValue("DisplayVersion") as string,
                                hive.ToString()));
                        }
                        catch (Exception)
                        {
                            // недоступный ключ — пропускаем
                        }
                    }
                }
                catch (Exception)
                {
                    // Hive недоступен — пропускаем
                }
            }
        }
        return result;
    }
}