using System.Windows;
using System.Windows.Data;
using Obhody.Desktop.ViewModels;

namespace Obhody.Desktop;

/// <summary>Видимость страницы по признаку Is* из ViewModel.</summary>
public sealed class PageVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, System.Globalization.CultureInfo culture) =>
        throw new NotSupportedException();
}