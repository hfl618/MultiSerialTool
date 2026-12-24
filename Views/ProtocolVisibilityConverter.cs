using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace MultiSerialTool.Views;

/// <summary>协议名匹配（支持 | 分隔多个取值）时显示，否则折叠</summary>
public sealed class ProtocolVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        string current = value as string ?? string.Empty;
        string[] candidates = (parameter as string ?? string.Empty).Split('|');

        foreach (string candidate in candidates)
        {
            if (string.Equals(current, candidate, StringComparison.Ordinal))
                return Visibility.Visible;
        }

        return Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => System.Windows.Data.Binding.DoNothing;
}
