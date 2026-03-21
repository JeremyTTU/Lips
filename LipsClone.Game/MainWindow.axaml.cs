using Avalonia.Controls;
using Avalonia.Markup.Xaml;

namespace LipsClone.Game;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        AvaloniaXamlLoader.Load(this);
    }
}
