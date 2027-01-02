using System.Globalization;
using Microsoft.Maui.Controls.Shapes;

namespace WorkshopVault.Mobile.Converters;

/// <summary>Inverts a boolean value.</summary>
public sealed class InvertedBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b ? !b : true;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is bool b && !b;
}

/// <summary>Returns true when a string is non-empty (not whitespace).</summary>
public sealed class StringNotEmptyConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is string s && !string.IsNullOrWhiteSpace(s);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Returns true when a string is null or whitespace.</summary>
public sealed class StringEmptyConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not string s || string.IsNullOrWhiteSpace(s);

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Returns true when an integer count is strictly positive.</summary>
public sealed class PositiveIntConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is int n && n > 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Returns true when an integer count is zero or less.</summary>
public sealed class ZeroIntConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is not int n || n <= 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Converts an integer 0..100 percentage into a 0.0..1.0 ProgressBar ratio.</summary>
public sealed class PercentToRatioConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            double d => Math.Clamp(d / 100.0, 0.0, 1.0),
            float f => Math.Clamp(f / 100.0, 0.0, 1.0),
            int i => Math.Clamp(i / 100.0, 0.0, 1.0),
            _ => 0.0
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Converts PNG bytes (such as Steam QR challenge PNG) into an <see cref="ImageSource"/>.</summary>
public sealed class BytesToImageSourceConverter : IValueConverter
{
    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not byte[] bytes || bytes.Length == 0)
            return null;

        return ImageSource.FromStream(() => new MemoryStream(bytes, writable: false));
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Returns true when a byte array is non-null and non-empty.</summary>
public sealed class BytesNotEmptyConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is byte[] bytes && bytes.Length > 0;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>Returns true when an integer equals the converter parameter integer.</summary>
public sealed class IntEqualsConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is int current && int.TryParse(parameter?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var expected))
            return current == expected;

        return false;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

/// <summary>
/// Resolves a vector path string key from <c>Resources/Styles/Icons.xaml</c> into a fresh <see cref="Geometry"/>
/// per <see cref="Microsoft.Maui.Controls.Shapes.Path"/> instance, avoiding shared-parent conflicts under XamlC.
/// </summary>
[ContentProperty(nameof(Key))]
[AcceptEmptyServiceProvider]
public sealed class IconGeometryExtension : IMarkupExtension<Geometry?>
{
    private static readonly PathGeometryConverter GeometryConverter = new();

    public string Key { get; set; } = string.Empty;

    public Geometry? ProvideValue(IServiceProvider serviceProvider)
    {
        if (string.IsNullOrWhiteSpace(Key))
            return null;

        if (Application.Current?.Resources.TryGetValue(Key, out var value) == true
            && value is string pathData
            && !string.IsNullOrWhiteSpace(pathData))
        {
            return GeometryConverter.ConvertFromInvariantString(pathData) as Geometry;
        }

        return null;
    }

    object? IMarkupExtension.ProvideValue(IServiceProvider serviceProvider) => ProvideValue(serviceProvider);
}
