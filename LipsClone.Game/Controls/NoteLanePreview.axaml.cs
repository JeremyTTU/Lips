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
        var minPitch = Song.MinPitch;
        var maxPitch = Song.MaxPitch;
        var pitchRange = Math.Max(1, maxPitch - minPitch);
        var duration = Math.Max(1d, Song.Duration.TotalSeconds);

        foreach (var note in windows)
        {
            var x = (note.StartTime.TotalSeconds / duration) * bounds.Width;
            var width = Math.Max(18, (note.Duration.TotalSeconds / duration) * bounds.Width);
            var y = note.IsRap
                ? GetRapNoteY(bounds.Height, 18)
                : bounds.Height - (((note.TargetPitch - minPitch) / (double)pitchRange) * (bounds.Height - 28)) - 24;
            if (note.IsRap)
            {
                DrawMicrophoneMarker(context, x, y, width, 18, Color.Parse("#FF6B2C"), Color.Parse("#FFD1BF"));
                continue;
            }

            var rect = new Rect(x, y, width, 18);

            context.FillRectangle(new SolidColorBrush(Color.Parse("#FF6B2C")), rect, 7);
            context.DrawRectangle(new Pen(new SolidColorBrush(Color.Parse("#FFD1BF")), 1), rect, 7);
        }
    }

    private static void DrawMicrophoneMarker(DrawingContext context, double noteX, double noteY, double noteWidth, double noteHeight, Color fillColor, Color strokeColor)
    {
        var markerSize = Math.Max(10, Math.Min(16, noteHeight));
        var centerX = noteX + Math.Min(noteWidth / 2d, markerSize * 0.7);
        var headRect = new Rect(centerX - markerSize * 0.28, noteY + 1, markerSize * 0.56, markerSize * 0.72);
        var brush = new SolidColorBrush(fillColor);
        var pen = new Pen(new SolidColorBrush(strokeColor), 1);

        context.FillRectangle(brush, headRect, markerSize * 0.28);
        context.DrawRectangle(pen, headRect, markerSize * 0.28);

        var stemTop = noteY + markerSize * 0.72;
        var stemBottom = noteY + markerSize + 1;
        context.DrawLine(pen, new Point(centerX, stemTop), new Point(centerX, stemBottom));
        context.DrawLine(pen, new Point(centerX - markerSize * 0.22, stemBottom), new Point(centerX + markerSize * 0.22, stemBottom));
    }

    private static double GetRapNoteY(double laneHeight, double noteHeight)
    {
        return (laneHeight - noteHeight) / 2d;
    }
}
