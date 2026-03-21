using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace LipsClone.Game;

public partial class LoadingWindow : Window
{
    public LoadingWindow()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
