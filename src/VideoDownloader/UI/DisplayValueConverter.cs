using System.Globalization;
using System.Windows.Data;

namespace VideoDownloader.Native;

// Presentation only: persisted option identifiers and worker progress strings
// remain compatible with existing checkpoints and parsers.
public sealed class DisplayValueConverter : IValueConverter
{
    public object Convert(object value,Type targetType,object parameter,CultureInfo culture) => Display(value?.ToString()??"");
    public object ConvertBack(object value,Type targetType,object parameter,CultureInfo culture) => System.Windows.Data.Binding.DoNothing;

    internal static string Display(string value)=>DownloadFormat.LocalizeDisplay(value);

    internal static string Bytes(long value)=>Display(DownloadFormat.Bytes(value));
    internal static string Speed(double value)=>Display(DownloadFormat.Speed(value));

    internal static string OptionId(string value) => value switch
    {
        "Лучшее"=>"Best", "Авто"=>"Auto", "Без ограничений"=>"Unlimited", _=>value
    };
}
