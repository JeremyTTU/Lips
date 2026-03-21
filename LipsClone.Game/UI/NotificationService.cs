using LipsClone.Game.Services;

namespace LipsClone.Game.UI;

public sealed class NotificationService
{
    public event EventHandler<string>? NotificationPublished;

    public void Publish(string message)
    {
        DiagnosticConsole.Info(message);
        NotificationPublished?.Invoke(this, message);
    }
}
