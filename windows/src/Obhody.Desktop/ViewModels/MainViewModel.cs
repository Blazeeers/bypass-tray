using System.Windows.Input;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Obhody.Application;
using Obhody.Domain;

namespace Obhody.Desktop.ViewModels;

/// <summary>
/// Состояние главного экрана. Один снимок питает граф, список и трей.
/// Все команды идут через SessionController; линии графа действий не несут.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private readonly SessionController _controller;

    [ObservableProperty]
    private GraphModel _graph = GraphModel.Empty;

    [ObservableProperty]
    private LinkState _linkState = LinkState.Connecting;

    [ObservableProperty]
    private DateTimeOffset? _lastSeenAt;

    [ObservableProperty]
    private string? _statusCaption;

    [ObservableProperty]
    private string? _deferredCaption;

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private bool _showListInsteadOfGraph;

    [ObservableProperty]
    private string? _selectedNodeId;

    public IReadOnlyList<CatalogNode> Nodes => _controller.Link.Snapshot?.Nodes ?? [];

    public MainViewModel(SessionController controller)
    {
        _controller = controller;
        _controller.LinkChanged += OnLinkChanged;
        _controller.CommandFailed += message => ErrorMessage = message;
    }

    public ActionAvailability StartAvailability => ActionAvailabilityRules.Start(_controller.Link);
    public ActionAvailability StopAvailability => ActionAvailabilityRules.Stop(_controller.Link);
    public ActionAvailability RestartAvailability => ActionAvailabilityRules.Restart(_controller.Link);
    public ActionAvailability PanicAvailability => ActionAvailabilityRules.PanicDisable(_controller.Link);

    private void OnLinkChanged(SnapshotLink link)
    {
        LinkState = link.State;
        LastSeenAt = link.LastSeenAt;
        Graph = link.Snapshot is { } snapshot ? GraphBuilder.Build(snapshot) : GraphModel.Empty;
        DeferredCaption = Graph.DeferredCaption;
        StatusCaption = BuildStatusCaption(link);
        OnPropertyChanged(nameof(Nodes));
        OnPropertyChanged(nameof(StartAvailability));
        OnPropertyChanged(nameof(StopAvailability));
        OnPropertyChanged(nameof(RestartAvailability));
        OnPropertyChanged(nameof(PanicAvailability));
    }

    private static string BuildStatusCaption(SnapshotLink link) => link.State switch
    {
        LinkState.Disconnected => link.Snapshot is null
            ? "Нет связи с ядром"
            : $"Нет связи с ядром. Последний снимок: {link.LastSeenAt:HH:mm:ss}",
        LinkState.Connecting => "Соединение с ядром…",
        _ => link.Snapshot?.Session switch
        {
            SessionState.Running => "Соединение работает",
            SessionState.Stopped => "Соединение остановлено",
            SessionState.Degraded => "Соединение degraded — путь не подтверждён",
            SessionState.Starting => "Запуск соединения…",
            SessionState.Stopping => "Остановка соединения…",
            SessionState.Recovery => "Восстановление после перезапуска",
            _ => null,
        } ?? "Ожидание состояния",
    };

    [RelayCommand]
    private Task RefreshAsync(CancellationToken ct) => _controller.RefreshSnapshotAsync(ct);

    [RelayCommand]
    private Task StartAsync(CancellationToken ct) => _controller.StartAsync(ct);

    [RelayCommand]
    private Task StopAsync(CancellationToken ct) => _controller.StopAsync(ct);

    [RelayCommand]
    private Task RestartAsync(CancellationToken ct) => _controller.RestartAsync(ct);

    [RelayCommand]
    private Task PanicAsync(CancellationToken ct) => _controller.PanicDisableAsync(ct);

    [RelayCommand]
    private Task SelectNodeAsync(string nodeId, CancellationToken ct) => _controller.SelectNodeAsync(nodeId, ct);

    [RelayCommand]
    private void ToggleView() => ShowListInsteadOfGraph = !ShowListInsteadOfGraph;

    [RelayCommand]
    private void DismissError() => ErrorMessage = null;

    /// <summary>«Оставить на потом»: отложенный выбор остаётся в ядре, подсказка скрывается.</summary>
    [RelayCommand]
    private void KeepDeferred() => DeferredCaption = null;
}