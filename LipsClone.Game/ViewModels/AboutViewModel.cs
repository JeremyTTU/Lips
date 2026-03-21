using LipsClone.Game.UI;

namespace LipsClone.Game.ViewModels;

public sealed class AboutViewModel : ViewModelBase
{
    public AboutViewModel(NavigationService navigationService)
    {
        BackCommand = new RelayCommand(() => navigationService.Navigate(AppScreen.MainMenu));
    }

    public string Summary =>
        "Lips Revival is a C# karaoke prototype built around external song assets, event-driven game systems, and now a desktop shell for navigating the experience.";

    public string TechDetails =>
        "Current milestone: graphical shell, song browsing, settings tuning, and MIDI-backed note previews. Next milestone: full gameplay scene, microphone input, and real MP4 playback.";

    public RelayCommand BackCommand { get; }
}
