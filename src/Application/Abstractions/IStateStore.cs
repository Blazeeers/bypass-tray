using BypassTray.Application.State;

namespace BypassTray.Application.Abstractions;

/// <summary>Хранилище текущего снимка состояния приложения (одно место, без дублей).</summary>
public interface IStateStore
{
    AppSnapshot? Current { get; }
    void Replace(AppSnapshot snapshot);
}

public sealed class InMemoryStateStore : IStateStore
{
    public AppSnapshot? Current { get; private set; }

    public void Replace(AppSnapshot snapshot) => Current = snapshot;
}