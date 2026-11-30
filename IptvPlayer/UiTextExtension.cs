using System.Windows.Markup;

namespace IptvPlayer;

[MarkupExtensionReturnType(typeof(string))]
public sealed class UiTextExtension(string source) : MarkupExtension
{
    public override object ProvideValue(IServiceProvider serviceProvider) => Ui.Text(source);
}
