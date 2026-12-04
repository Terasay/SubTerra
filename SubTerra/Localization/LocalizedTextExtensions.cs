using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Markup;

namespace SubTerra.Localization;

[MarkupExtensionReturnType(typeof(object))]
public sealed class TextExtension(string text) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) =>
        new Binding(nameof(InterfaceLanguage.Current))
        {
            Source = InterfaceLanguage.Shared,
            Mode = BindingMode.OneWay,
            Converter = new TextConverter(text)
        }.ProvideValue(serviceProvider);

    private sealed class TextConverter(string source) : IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            InterfaceLanguage.Translate(source);

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            Binding.DoNothing;
    }
}

[MarkupExtensionReturnType(typeof(object))]
public sealed class DisplayExtension(string path) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        var binding = new MultiBinding { Converter = DisplayConverter.Instance, Mode = BindingMode.OneWay };
        binding.Bindings.Add(new Binding(path) { Mode = BindingMode.OneWay });
        binding.Bindings.Add(new Binding(nameof(InterfaceLanguage.Current)) { Source = InterfaceLanguage.Shared });
        return binding.ProvideValue(serviceProvider);
    }

    private sealed class DisplayConverter : IMultiValueConverter
    {
        public static DisplayConverter Instance { get; } = new();

        public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
            values[0] is string source ? InterfaceLanguage.Translate(source) : values[0];

        public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
            [Binding.DoNothing, Binding.DoNothing];
    }
}
