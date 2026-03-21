using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LipsClone.Game.Models;

namespace LipsClone.Game.Controls;

public sealed class NoteLanePreview : Control
{
    public static readonly StyledProperty<Song?> SongProperty =
        AvaloniaProperty.Register<NoteLanePreview, Song?>(nameof(Song));

    public Song? Song
    {
        get => GetValue(SongProperty);
        set => SetValue(SongProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var bounds = Bounds;
        context.FillRectangle(new SolidColorBrush(Color.Parse("#09151B")), bounds);

        for (var row = 0; row < 6; row++)
        {
            var y = bounds.Height / 6d * row;
            context.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#183542")), 1), new Point(0, y), new Point(bounds.Width, y));
        }

        if (Song?.PitchWindows.Count is not > 0)
        {
            return;
        }

        var windows = Song.PitchWindows;
        var minPitch = windows.Min(static note => note.TargetMidiNote) - 1;
        var maxPitch = windows.Max(static note => note.TargetMidiNote) + 1;
        var pitchRange = Math.Max(1, maxPitch - minPitch);
        var duration = Math.Max(1d, Song.Duration.TotalSeconds);

        foreach (var note in windows)
        {
            var x = (note.StartTime.TotalSeconds / duration) * bounds.Width;
            var width = Math.Max(18, (note.Duration.TotalSeconds / duration) * bounds.Width);
            var relativePitch = (note.TargetMidiNote - minPitch) / (double)pitchRange;
            var y = bounds.Height - (relativePitch * (bounds.Height - 28)) - 24;
            var rect = new Rect(x, y, width, 18);

            context.FillRectangle(new SolidColorBrush(Color.Parse("#FF6B2C")), rect, 7);
            context.DrawRectangle(new Pen(new SolidColorBrush(Color.Parse("#FFD1BF")), 1), rect, 7);
        }
    }
}
