using System.Globalization;
using System.Windows.Data;
using System.Windows.Markup;
using ModbusWorkbench.Core;

namespace ModbusWorkbench.Desktop;

public sealed class LocalizeExtension(string english, string chinese) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new Binding(nameof(WorkbenchLanguage.UseChinese))
        {
            Source = WorkbenchLanguage.Current,
            Mode = BindingMode.OneWay,
            Converter = new LocalizedTextConverter(english, chinese)
        };
        return binding.ProvideValue(serviceProvider);
    }

    private sealed class LocalizedTextConverter(string english, string chinese) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            WorkbenchLanguage.Select(value is true, english, chinese);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }
}
