using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using AxelCleaner.Core.Cleaning;
using AxelCleaner.Core.Infrastructure;

namespace AxelCleaner.Views;

public sealed class InverseBoolConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value is not true;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => value is not true;
}

public sealed class InverseBoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
        => value is true ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

public sealed class RiskBrushConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value switch
    {
        RiskLevel.Safe => new SolidColorBrush(Color.FromRgb(0xB4, 0xEE, 0x5B)),
        RiskLevel.Moderate => new SolidColorBrush(Color.FromRgb(0xF3, 0xC6, 0x3A)),
        RiskLevel.Aggressive => new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x72)),
        _ => Brushes.White
    };
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

public sealed class LogBrushConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c) => value switch
    {
        LogLevel.Good => new SolidColorBrush(Color.FromRgb(0xB4, 0xEE, 0x5B)),
        LogLevel.Warn => new SolidColorBrush(Color.FromRgb(0xF3, 0xC6, 0x3A)),
        LogLevel.Error => new SolidColorBrush(Color.FromRgb(0xFF, 0x7A, 0x72)),
        LogLevel.Trace => new SolidColorBrush(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF)),
        _ => new SolidColorBrush(Color.FromArgb(0xDD, 0xFF, 0xFF, 0xFF))
    };
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Visible when the bound number is greater than zero.</summary>
public sealed class PositiveToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        var visible = value switch
        {
            int i => i > 0,
            long l => l > 0,
            double d => d > 0,
            _ => false
        };
        return visible ? Visibility.Visible : Visibility.Collapsed;
    }
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

public sealed class EmptyStringToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
        => string.IsNullOrWhiteSpace(value as string) ? Visibility.Collapsed : Visibility.Visible;
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Multiplies a 0..1 fraction by the width passed as ConverterParameter.</summary>
public sealed class FractionToWidthConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        var fraction = value is double d ? d : 0;
        var width = double.TryParse(p as string, NumberStyles.Any, CultureInfo.InvariantCulture, out var w) ? w : 100;
        return Math.Clamp(fraction, 0, 1) * width;
    }
    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>
/// Turns a 0..100 percentage into an Ellipse StrokeDashArray that draws an arc of that
/// length. The parameter is the circle's circumference expressed in stroke-thickness
/// units, because WPF measures dash segments in multiples of StrokeThickness.
/// </summary>
public sealed class ProgressToDashConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
    {
        var percent = value is double d ? Math.Clamp(d, 0, 100) : 0;
        var total = double.TryParse(p as string, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : 58.0;
        var filled = total * percent / 100.0;
        return new DoubleCollection { Math.Max(filled, 0.0001), Math.Max(total - filled, 0.0001) };
    }

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>Visible only while the bound value equals the parameter. Drives the tab panels.</summary>
public sealed class EqualsVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
        => string.Equals(value?.ToString(), p?.ToString(), StringComparison.OrdinalIgnoreCase)
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object ConvertBack(object value, Type t, object p, CultureInfo c) => Binding.DoNothing;
}

/// <summary>True when the bound value equals the parameter — used for radio-style filters.</summary>
public sealed class EnumEqualsConverter : IValueConverter
{
    public object Convert(object value, Type t, object p, CultureInfo c)
        => string.Equals(value?.ToString(), p?.ToString(), StringComparison.OrdinalIgnoreCase);

    public object ConvertBack(object value, Type t, object p, CultureInfo c)
        => value is true && p is not null ? p : Binding.DoNothing;
}
