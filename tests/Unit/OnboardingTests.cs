using BypassTray.Application.Components;
using BypassTray.Application.Onboarding;
using BypassTray.Application.Settings;
using Xunit;

namespace BypassTray.Unit;

public class OnboardingTests
{
    [Fact]
    public void ShouldShow_FreshInstall_Shows()
    {
        Assert.True(OnboardingRules.ShouldShow(new ClientSettings(), settingsFileExisted: false));
    }

    [Fact]
    public void ShouldShow_ExistingWithoutCore_FieldsShowOnce()
    {
        var settings = new ClientSettings(); // OnboardingCompleted не задан (старая установка)
        Assert.True(OnboardingRules.ShouldShow(settings, settingsFileExisted: true));
    }

    [Fact]
    public void ShouldShow_ExistingWithCore_NotCompleted_StillShows()
    {
        // Старые настройки с путями, но OnboardingCompleted != true — мастер показывается
        // (независимо от заполненности путей), иначе установка его никогда не увидит.
        var settings = new ClientSettings { CoreDir = @"C:\some\data" };
        Assert.True(OnboardingRules.ShouldShow(settings, settingsFileExisted: true));
        var withExe = new ClientSettings { CoreExePath = @"C:\some\bypass-manager.exe" };
        Assert.True(OnboardingRules.ShouldShow(withExe, settingsFileExisted: true));
    }

    [Fact]
    public void ShouldShow_Completed_NeverShows()
    {
        var settings = new ClientSettings { OnboardingCompleted = true };
        Assert.False(OnboardingRules.ShouldShow(settings, settingsFileExisted: false));
        Assert.False(OnboardingRules.ShouldShow(settings, settingsFileExisted: true));
        // Завершённый мастер с заполненными путями тоже не показывается.
        var withPaths = new ClientSettings
        {
            OnboardingCompleted = true,
            CoreDir = @"C:\some\data",
            CoreExePath = @"C:\some\bypass-manager.exe",
        };
        Assert.False(OnboardingRules.ShouldShow(withPaths, settingsFileExisted: true));
    }

    [Fact]
    public void ShouldShow_OnlyCompletedKeyMatters()
    {
        // Условие показа зависит только от OnboardingCompleted: любые комбинации путей/файла
        // дают одинаковый результат.
        var notCompleted = new ClientSettings();
        Assert.True(OnboardingRules.ShouldShow(notCompleted, settingsFileExisted: false));
        Assert.True(OnboardingRules.ShouldShow(notCompleted, settingsFileExisted: true));
        Assert.True(OnboardingRules.ShouldShow(new ClientSettings { CoreDir = @"C:\d" }, settingsFileExisted: false));
        Assert.True(OnboardingRules.ShouldShow(new ClientSettings { CoreDir = @"C:\d", CoreExePath = @"C:\e.exe" }, settingsFileExisted: true));
    }

    [Fact]
    public void Controller_Steps_BackSkipFinish()
    {
        var controller = new OnboardingController();
        Assert.Equal(OnboardingStep.Welcome, controller.Current);
        Assert.False(controller.CanGoBack);
        Assert.False(controller.CanSkip);
        controller.Next();
        Assert.Equal(OnboardingStep.Core, controller.Current);
        Assert.True(controller.CanGoBack);
        controller.Back();
        Assert.Equal(OnboardingStep.Welcome, controller.Current);
        Assert.False(controller.CanGoBack);
    }

    [Fact]
    public void Controller_ComponentsAndCheck_CanSkip()
    {
        var controller = new OnboardingController();
        controller.Next(); // Core
        controller.Next(); // Components
        Assert.True(controller.CanSkip);
        controller.Skip();
        Assert.Equal(OnboardingStep.Done, controller.Current);
        Assert.False(controller.CanSkip);
        Assert.False(controller.CanGoNext);
    }

    [Fact]
    public void Controller_ErrorOnCheck_DoesNotBlockNext()
    {
        var controller = new OnboardingController();
        controller.Next();
        controller.Next();
        controller.Next(); // Check — ошибка проверки не блокирует «Далее»
        Assert.True(controller.CanGoNext);
        controller.Next();
        Assert.Equal(OnboardingStep.Done, controller.Current);
    }

    [Fact]
    public void Finish_SetsOnboardingCompleted_AndInvokesCallback()
    {
        var controller = new OnboardingController();
        var settings = new ClientSettings();
        var called = false;
        controller.Finish(settings, () => called = true);
        Assert.True(settings.OnboardingCompleted);
        Assert.True(called);
        Assert.Equal(OnboardingStep.Done, controller.Current);
    }

    [Fact]
    public void ComponentRows_SummaryText_ListsMissing()
    {
        var rows = new[]
        {
            new WizardComponentRow(ComponentCatalog.Xray, "xray", true, "p", "PATH", null, false, false, false),
            new WizardComponentRow(ComponentCatalog.SingBox, "sing-box", false, null, "—", null, false, false, false),
            new WizardComponentRow(ComponentCatalog.Zapret2, "zapret2", false, null, "—", null, true, false, false),
        };
        var summary = WizardComponentRows.BuildSummaryText(rows);
        Assert.Contains("sing-box", summary);
        Assert.Contains("zapret2", summary);
        Assert.DoesNotContain("xray", summary);
    }

    [Fact]
    public void ComponentRows_FoundRow_DetailHasPathAndSource()
    {
        var row = new WizardComponentRow(ComponentCatalog.Xray, "xray", true, @"C:\xray.exe", "PATH", "1.8.24", false, false, false);
        Assert.Contains(@"C:\xray.exe", row.DetailText);
        Assert.Contains("PATH", row.DetailText);
        Assert.Contains("1.8.24", row.DetailText);
    }

    [Fact]
    public void ComponentRows_ServiceModule_HintModules()
    {
        var row = new WizardComponentRow(ComponentCatalog.Zapret2, "zapret2", false, null, "—", null, true, false, false);
        Assert.Contains("«Модули»", row.DetailText);
    }
}