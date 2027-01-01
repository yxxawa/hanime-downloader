using System.Globalization;
using System.Windows.Data;

namespace Hanime1Downloader.CSharp.Converters;

/// <summary>把可用宽度换算为固定比例高度，用于左栏四列中自适应宽度的 16:9 封面。</summary>
public sealed class AspectRatioHeightConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not double width || !Double.IsFinite(width) || width <= 0)
        {
            return 0d;
        }

        var ratio = 9d / 16d;
        if (parameter is string text &&
            Double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed) &&
            Double.IsFinite(parsed) && parsed > 0)
        {
            ratio = parsed;
        }

        return Math.Round(width * ratio, 2);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
