using BypassTray.App.ViewModels;
using Xunit;

namespace BypassTray.Unit;

/// <summary>
/// Этап 16: CanExecute не «замерзает» — команды с гейтами IsConnected/IsBusy
/// переоцениваются при смене общего состояния. Срабатывание CommandManager.RequerySuggested
/// headless не проверяется (InvalidateRequerySuggested требует диспетчер UI);
/// проводка аксессоров — на уровне живого гейта и VM-репейзера ниже.
/// </summary>
public class RelayCommandCanExecuteTests
{
    [Fact]
    public void RaiseCanExecuteChanged_NotifiesSubscriber()
    {
        var raised = 0;
        var command = new RelayCommand(() => { });
        command.CanExecuteChanged += (_, _) => raised++;
        command.RaiseCanExecuteChanged();
        Assert.Equal(1, raised);
    }

    [Fact]
    public void CanExecute_EvaluatesGateAtCallTime()
    {
        var gate = false;
        var command = new RelayCommand(() => { }, () => gate);
        Assert.False(command.CanExecute(null));
        gate = true;
        Assert.True(command.CanExecute(null));
    }

    [Fact]
    public void RelayCommandParam_CanExecute_EvaluatesGateAtCallTime()
    {
        var gate = false;
        var command = new RelayCommandParam<string>(_ => { }, g => gate);
        Assert.False(command.CanExecute("x"));
        Assert.False(command.CanExecute(42)); // не T — выключено
        gate = true;
        Assert.True(command.CanExecute("x"));
    }

    [Fact]
    public void MainViewModel_ConnectTransition_ReEvaluatesIsConnectedGatedCommands()
    {
        var gateway = new FakeGateway { IsConnected = false };
        var vm = new MainViewModel(gateway, @"C:\data", @"C:\data");

        // При загрузке (не подключено) команды с гейтом IsConnected выключены.
        Assert.False(vm.CreateProfileCommand.CanExecute(null));
        Assert.False(vm.RefreshProfilesCommand.CanExecute(null));
        Assert.False(vm.SaveAutomationCommand.CanExecute(null));
        Assert.False(vm.ExplainDecisionCommand.CanExecute(null));
        Assert.False(vm.RefreshModulesCommand.CanExecute(null));
        Assert.False(vm.RefreshMarkersCommand.CanExecute(null));
        Assert.False(vm.RunChecksNowCommand.CanExecute(null));

        // Подключение: ApplySnapshot замечает смену IsConnected и дёргает полный репейзер.
        gateway.IsConnected = true;
        vm.ApplySnapshot(gateway.Snapshot);

        Assert.True(vm.CreateProfileCommand.CanExecute(null));
        Assert.True(vm.RefreshProfilesCommand.CanExecute(null));
        Assert.True(vm.SaveAutomationCommand.CanExecute(null));
        Assert.True(vm.ExplainDecisionCommand.CanExecute(null));
        Assert.True(vm.RefreshModulesCommand.CanExecute(null));
        Assert.True(vm.RefreshMarkersCommand.CanExecute(null));
        Assert.True(vm.RunChecksNowCommand.CanExecute(null));

        // Отключение: гейт снова закрывается.
        gateway.IsConnected = false;
        vm.ApplySnapshot(gateway.Snapshot);
        Assert.False(vm.CreateProfileCommand.CanExecute(null));
    }
}