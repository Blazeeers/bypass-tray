using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media.Animation;
using BypassTray.App.GraphView;
using BypassTray.App.ViewModels;
using BypassTray.Application.Navigation;

namespace BypassTray.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();

        // Анимации (граф и переходы) — только при включённой системной настройке (этап 2а).
        GraphCanvas.AnimationsEnabled = SystemParameters.ClientAreaAnimation;

        // Клики по графу → ViewModel (UI не обращается к сокету напрямую).
        // Канвас внутри DataTemplate: обработчик ставится на уровне окна (маршрутные события всплывают).
        AddHandler(GraphCanvas.VertexClickedEvent, new RoutedEventHandler((_, e) =>
        {
            if (DataContext is MainViewModel vm && e is GraphVertexClickedEventArgs args)
                vm.OnGraphVertexClicked(args.VertexId);
        }));
        AddHandler(GraphCanvas.EdgeClickedEvent, new RoutedEventHandler((_, e) =>
        {
            if (DataContext is MainViewModel vm && e is GraphEdgeClickedEventArgs args)
                vm.OnGraphEdgeClicked(args.Edge);
        }));

        DataContextChanged += (_, e) =>
        {
            if (e.OldValue is MainViewModel oldVm)
            {
                oldVm.PropertyChanged -= OnViewModelPropertyChanged;
                oldVm.PickComponentFileRequested -= OnPickComponentFile;
            }
            SubscribeViewModel(e.NewValue as MainViewModel);
        };
    }

    /// <summary>Плавный переход между экранами: fade+slide 180 мс на смену CurrentScreen.</summary>
    private void SubscribeViewModel(MainViewModel? vm)
    {
        if (vm is not null)
        {
            vm.PropertyChanged += OnViewModelPropertyChanged;
            vm.PickComponentFileRequested += OnPickComponentFile;
        }
    }

    /// <summary>«Указать файл…» для компонента: диалог OpenFileDialog → adopt из выбранного пути.</summary>
    private void OnPickComponentFile(string componentId)
    {
        if (DataContext is not MainViewModel vm)
            return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Укажите файл компонента " + componentId,
            Filter = "Все файлы|*.*|Исполняемый файл|*.exe",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) == true)
            _ = vm.ComponentFilePickedAsync(componentId, dialog.FileName);
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(MainViewModel.CurrentScreen))
            return;
        if (!SystemParameters.ClientAreaAnimation)
            return; // анимации выключены системной настройкой — переход без fade+slide
        var host = ScreenHost;
        if (host is null)
            return;
        var storyboard = new Storyboard();
        var fade = new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180));
        Storyboard.SetTarget(fade, host);
        Storyboard.SetTargetProperty(fade, new PropertyPath(UIElement.OpacityProperty));
        var slide = new DoubleAnimation(14, 0, TimeSpan.FromMilliseconds(180));
        Storyboard.SetTarget(slide, host);
        Storyboard.SetTargetProperty(slide, new PropertyPath("(UIElement.RenderTransform).(TranslateTransform.X)"));
        storyboard.Children.Add(fade);
        storyboard.Children.Add(slide);
        storyboard.Begin(host);
    }

    /// <summary>
    /// Номер экрана по горячим клавишам: Ctrl/Alt+1..9 → 1..9, 0 → 10, - → 11, = → 12.
    /// Без модификаторов — null (ввод в поля не перехватываем). Чистая функция для тестов.
    /// </summary>
    public static int? ParseScreenNumber(ModifierKeys modifiers, Key key)
    {
        if ((modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) == 0)
            return null;
        return key switch
        {
            >= Key.D1 and <= Key.D9 => key - Key.D1 + 1,
            Key.D0 => 10,
            Key.OemMinus => 11,
            Key.OemPlus => 12,
            _ => null,
        };
    }

    /// <summary>
    /// Фокус в поле ввода/редактирования (TextBox, PasswordBox, редактируемый ComboBox):
    /// горячие клавиши не срабатывают, чтобы не перехватывать ввод (этап 2а). IME-композиция
    /// идёт внутри TextBox — покрыта тем же случаем.
    /// </summary>
    public static bool IsTextInput(DependencyObject? element) => element switch
    {
        System.Windows.Controls.TextBox or System.Windows.Controls.PasswordBox => true,
        System.Windows.Controls.ComboBox combo => combo.IsEditable,
        _ => false,
    };

    // Обработчик на уровне окна (PreviewKeyDown — всплывает из любого фокуса):
    // Ctrl/Alt+цифры переключают экраны, F2 — подключение/сеанс; обычный ввод в поля не трогаем.
    private void OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;

        // Ввод в поле не перехватываем (кроме Esc: он закрывает панели и оверлеи).
        if (e.Key != Key.Escape && IsTextInput(Keyboard.FocusedElement as DependencyObject))
            return;

        // Alt/Ctrl+1..9 — экраны 1..9; 0 — 10; - — 11; = — 12 (порядок рейла).
        // Alt/Ctrl+стрелка вправо/влево — переключение экранов по порядку.
        if (ParseScreenNumber(Keyboard.Modifiers, e.Key) is { } number)
        {
            var screen = ScreenCatalog.ByKey(number);
            if (screen is not null)
                vm.Navigate(screen);
            e.Handled = true;
            return;
        }
        if ((Keyboard.Modifiers & (ModifierKeys.Control | ModifierKeys.Alt)) != 0)
        {
            if (e.Key == Key.Right)
            {
                vm.CycleScreens(true);
                e.Handled = true;
                return;
            }
            if (e.Key == Key.Left)
            {
                vm.CycleScreens(false);
                e.Handled = true;
                return;
            }
        }

        if (e.Key == Key.Escape)
        {
            // Единый порядок: сначала закрывается открытое (навигация → карточка →
            // подробности графа), и только если закрывать нечего — Esc снимает выбор (этапы 2а, 3).
            switch (ShellLayout.ResolveEsc(vm.NavOverlayOpen, vm.IsCardExpanded, vm.IsGraphDetailsOpen, vm.SelectedScreen is not null))
            {
                case EscOutcome.CloseNav:
                    vm.CollapseNav();
                    NavToggleButton.Focus(); // фокус — кнопке, открывшей навигацию
                    break;
                case EscOutcome.CloseCard:
                    vm.CollapseCard();
                    // Фокус — кнопке, открывшей карточку («Развернуть»). Свёрнутый вид станет
                    // видимым на следующем layout-проходе, поэтому фокус откладываем.
                    Dispatcher.BeginInvoke(
                        () => CardExpandButton.Focus(),
                        System.Windows.Threading.DispatcherPriority.Loaded);
                    break;
                case EscOutcome.CloseGraphDetails:
                    // Панель подробностей закрывается; фокус возвращает сама главная
                    // (событие GraphDetailsClosed — фокус корню DashboardView).
                    vm.CloseGraphDetails();
                    break;
                case EscOutcome.Deselect:
                    vm.Deselect();
                    break;
            }
            e.Handled = true;
            return;
        }

        if (e.Key == Key.F2)
        {
            vm.ToggleConnectCommand.Execute(null);
            e.Handled = true;
        }
    }

    /// <summary>Ширина окна изменилась: пересчёт режима навигации (пороги — ShellLayout.ModeForWidth).</summary>
    private void OnWindowSizeChanged(object sender, System.Windows.SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.SetWindowWidth(e.NewSize.Width);
    }

    /// <summary>Ширина рабочей области изменилась: признак узкого содержимого экранов (этап 2б, гистерезис в VM).</summary>
    private void OnScreenHostSizeChanged(object sender, System.Windows.SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.SetContentWidth(e.NewSize.Width);
    }

    /// <summary>Стартовый размер ограничиваем рабочей областью текущего монитора.</summary>
    private void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        var area = SystemParameters.WorkArea;
        var (w, h) = ShellLayout.ClampToWorkArea(Width, Height, area.Width, area.Height);
        Width = Math.Max(w, MinWidth);
        Height = Math.Max(h, MinHeight);
        if (DataContext is MainViewModel vm)
            vm.SetWindowWidth(Width);
    }
}
