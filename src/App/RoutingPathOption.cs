namespace BypassTray.App;

/// <summary>
/// Пункт списка «Куда направить» в редакторе правила: значение — схема ядра (path),
/// подпись — русская. ComboBox использует SelectedValuePath="Value", отображает ToString().
/// </summary>
public sealed class RoutingPathOption(string value, string label)
{
    public string Value { get; } = value;

    public override string ToString() => label;

    public static IReadOnlyList<RoutingPathOption> All { get; } =
    [
        new("vpn", "VPN"),
        new("direct", "Напрямую"),
        new("block", "Блокировка"),
        new("zapret", "Zapret"),
        new("tgws", "TGWS"),
        new("auto", "Авто"),
    ];
}