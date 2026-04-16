using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using LipsClone.Game.Models;
using LipsClone.Game.UI;

namespace LipsClone.Game.Controls;

public sealed class GameplayOverlayControl : Control
{
    public static readonly StyledProperty<GameplaySceneState> SceneStateProperty =
        AvaloniaProperty.Register<GameplayOverlayControl, GameplaySceneState>(nameof(SceneState), GameplaySceneState.Empty);

    public GameplaySceneState SceneState
    {
        get => GetValue(SceneStateProperty);
        set => SetValue(SceneStateProperty, value);
    }

    public GameplayOverlayControl()
    {
        AffectsRender<GameplayOverlayControl>(SceneStateProperty);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);

        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
        {
            return;
        }

        DrawBackdrop(context, bounds);
        DrawPlayerHud(context, bounds);

        if (SceneState.Song is null)
        {
            DrawCenteredText(context, bounds.Center, "No song selected", 30, Colors.White);
            return;
        }

        DrawPianoRoll(context, bounds, SceneState.Song, SceneState.SongTime, true, SceneState.PlayerOneName, Color.Parse("#FF445A"));
        DrawPianoRoll(context, bounds, SceneState.Song, SceneState.SongTime, false, SceneState.PlayerTwoName, Color.Parse("#40B8FF"), SceneState.ShowPlayerTwo);
        DrawLyrics(context, bounds, SceneState.Song, SceneState.SongTime, SceneState.ShowPlayerTwo);

        if (SceneState.IsPreroll)
        {
            var countdown = Math.Max(1, (int)Math.Ceiling(SceneState.PrerollRemaining.TotalSeconds));
            DrawCenteredText(context, new Point(bounds.Width / 2, bounds.Height / 2 - 150), $"Get Ready  {countdown}", 38, Colors.White);
        }
        else if (SceneState.IsFinished)
        {
            DrawCenteredText(context, new Point(bounds.Width / 2, bounds.Height / 2 - 150), "Song Complete", 38, Colors.White);
        }
    }

    private static void DrawBackdrop(DrawingContext context, Rect bounds)
    {
        context.FillRectangle(new SolidColorBrush(Color.FromArgb(70, 4, 10, 14)), bounds);
        context.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#CFAF30")), 3), new Point(20, 78), new Point(bounds.Width - 20, 78));
        context.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#CFAF30")), 3), new Point(20, bounds.Height - 78), new Point(bounds.Width - 20, bounds.Height - 78));
    }

    private void DrawPlayerHud(DrawingContext context, Rect bounds)
    {
        DrawNameAndScore(context, new Point(34, 26), SceneState.PlayerOneName, SceneState.PlayerOneScore, Color.Parse("#FF445A"));

        if (SceneState.ShowPlayerTwo)
        {
            DrawNameAndScore(context, new Point(34, bounds.Height - 62), SceneState.PlayerTwoName, SceneState.PlayerTwoScore, Color.Parse("#40B8FF"));
        }
    }

    private void DrawNameAndScore(DrawingContext context, Point position, string playerName, string score, Color accent)
    {
        var accentBrush = new SolidColorBrush(accent);
        context.FillRectangle(accentBrush, new Rect(position.X, position.Y + 10, 18, 18), 6);
        DrawText(context, playerName, 24, FontWeight.Bold, Brushes.White, new Point(position.X + 28, position.Y));
        DrawText(context, score, 24, FontWeight.Black, Brushes.White, new Point(position.X + 220, position.Y));
    }

    private void DrawPianoRoll(
        DrawingContext context,
        Rect bounds,
        Song song,
        TimeSpan currentTime,
        bool isTop,
        string playerName,
        Color accent,
        bool visible = true)
    {
        if (!visible && !isTop)
        {
            return;
        }

        var laneTop = isTop ? 100d : bounds.Height - 230d;
        var laneHeight = 120d;
        var laneRect = new Rect(26, laneTop, bounds.Width - 52, laneHeight);
        var accentBrush = new SolidColorBrush(accent);
        var guideBrush = new SolidColorBrush(Color.FromArgb(160, 18, 33, 40));

        context.FillRectangle(new SolidColorBrush(Color.FromArgb(90, 9, 21, 27)), laneRect, 24);

        for (var row = 0; row < 5; row++)
        {
            var y = laneRect.Top + row * laneHeight / 4;
            context.DrawLine(new Pen(guideBrush, 1), new Point(laneRect.Left, y), new Point(laneRect.Right, y));
        }

        const double pixelsPerSecond = 170;
        var centerX = laneRect.Left + laneRect.Width * 0.35;
        DrawBeatGrid(context, song, currentTime, centerX, pixelsPerSecond, laneRect);

        var notes = song.PitchWindows;
        var minPitch = song.MinPitch;
        var maxPitch = song.MaxPitch;
        var pitchRange = Math.Max(1, maxPitch - minPitch);

        foreach (var note in notes)
        {
            var noteStartX = GetTimelineX(note.StartTime, currentTime, centerX, pixelsPerSecond);
            var noteEndX = GetTimelineX(note.StartTime + note.Duration, currentTime, centerX, pixelsPerSecond);
            var noteWidth = Math.Max(2, noteEndX - noteStartX);

            if (noteEndX < laneRect.Left - 40 || noteStartX > laneRect.Right + 40)
            {
                continue;
            }

            var noteY = note.IsRap
                ? GetRapNoteY(laneRect)
                : laneRect.Bottom - 22 - (((note.TargetPitch - minPitch) / (double)pitchRange) * (laneRect.Height - 30));
            if (note.IsRap)
            {
                DrawMicrophoneMarker(context, noteStartX, noteY, noteWidth, 16, accent, Colors.White);
                DrawAttachedLyric(context, NormalizeLyric(note.Lyric), noteStartX + noteWidth / 2, noteY + 18, Colors.White);
                continue;
            }

            var rect = new Rect(noteStartX, noteY, noteWidth, 16);
            context.FillRectangle(accentBrush, rect, 7);
            context.DrawRectangle(new Pen(new SolidColorBrush(Colors.White), 1.4), rect, 7);
        }

        context.DrawLine(new Pen(accentBrush, 2), new Point(centerX, laneRect.Top), new Point(centerX, laneRect.Bottom));
    }

    private void DrawLyrics(DrawingContext context, Rect bounds, Song song, TimeSpan currentTime, bool showPlayerTwo)
    {
        var lyricNotes = song.PitchWindows
            .Where(note => Math.Abs((note.StartTime - currentTime).TotalSeconds) < 4.5)
            .OrderBy(note => note.StartTime)
            .ToList();

        if (lyricNotes.Count == 0)
        {
            return;
        }

        const double pixelsPerSecond = 170;
        var centerX = bounds.Width * 0.5;
        var textY = bounds.Height * 0.47;

        foreach (var note in lyricNotes)
        {
            var delta = (note.StartTime - currentTime).TotalSeconds;
            var x = centerX + delta * pixelsPerSecond;
            var isActive = currentTime >= note.StartTime && currentTime <= note.StartTime + note.Duration;
            var brush = isActive ? (IBrush)Brushes.White : new SolidColorBrush(Color.FromArgb(200, 220, 220, 220));
            var size = isActive ? 34d : 24d;
            DrawText(context, note.Lyric, size, FontWeight.Black, brush, new Point(x, textY), TextAlignment.Center);

            if (isActive)
            {
                var progress = Math.Clamp((currentTime - note.StartTime).TotalMilliseconds / note.Duration.TotalMilliseconds, 0, 1);
                var bounce = Math.Sin(progress * Math.PI) * 22;
                context.DrawEllipse(new SolidColorBrush(Color.Parse("#FF445A")), null, new Point(x, textY - 44 - bounce), 10, 10);

                if (showPlayerTwo)
                {
                    context.DrawEllipse(new SolidColorBrush(Color.Parse("#40B8FF")), null, new Point(x, textY + 52 + bounce), 10, 10);
                }
            }
        }
    }

    private static void DrawCenteredText(DrawingContext context, Point center, string text, double fontSize, Color color)
    {
        var brush = new SolidColorBrush(color);
        var formatted = CreateText(text, fontSize, FontWeight.Black, brush, TextAlignment.Center);
        context.DrawText(formatted, new Point(center.X - formatted.Width / 2, center.Y - formatted.Height / 2));
    }

    private static void DrawText(
        DrawingContext context,
        string text,
        double fontSize,
        FontWeight fontWeight,
        IBrush brush,
        Point position,
        TextAlignment alignment = TextAlignment.Left)
    {
        var formatted = CreateText(text, fontSize, fontWeight, brush, alignment);
        var x = alignment == TextAlignment.Center ? position.X - formatted.Width / 2 : position.X;
        context.DrawText(formatted, new Point(x, position.Y));
    }

    private static FormattedText CreateText(string text, double fontSize, FontWeight fontWeight, IBrush brush, TextAlignment alignment)
    {
        return new FormattedText(
            text,
            System.Globalization.CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            new Typeface(Typeface.Default.FontFamily, FontStyle.Normal, fontWeight),
            fontSize,
            brush)
        {
            TextAlignment = alignment
        };
    }

    private static string NormalizeLyric(string lyric)
    {
        return lyric.Replace("~", string.Empty).Trim();
    }

    private static void DrawAttachedLyric(DrawingContext context, string lyric, double centerX, double y, Color color)
    {
        if (string.IsNullOrWhiteSpace(lyric))
        {
            return;
        }

        DrawText(context, lyric, 16, FontWeight.Bold, new SolidColorBrush(color), new Point(centerX, y), TextAlignment.Center);
    }

    private static void DrawMicrophoneMarker(DrawingContext context, double noteX, double noteY, double noteWidth, double noteHeight, Color fillColor, Color strokeColor)
    {
        var markerSize = Math.Max(12, Math.Min(18, noteHeight + 4));
        var centerX = noteX + Math.Min(noteWidth / 2d, markerSize * 0.75);
        var headRect = new Rect(centerX - markerSize * 0.28, noteY - 1, markerSize * 0.56, markerSize * 0.72);
        var brush = new SolidColorBrush(fillColor);
        var pen = new Pen(new SolidColorBrush(strokeColor), 1.2);

        context.FillRectangle(brush, headRect, markerSize * 0.28);
        context.DrawRectangle(pen, headRect, markerSize * 0.28);

        var stemTop = noteY + markerSize * 0.66;
        var stemBottom = noteY + markerSize + 2;
        context.DrawLine(pen, new Point(centerX, stemTop), new Point(centerX, stemBottom));
        context.DrawLine(pen, new Point(centerX - markerSize * 0.24, stemBottom), new Point(centerX + markerSize * 0.24, stemBottom));
    }

    private static double GetRapNoteY(Rect laneRect)
    {
        const double rapNoteHeight = 16d;
        return laneRect.Top + ((laneRect.Height - rapNoteHeight) / 2d);
    }

    private static void DrawBeatGrid(DrawingContext context, Song song, TimeSpan currentTime, double hitLineX, double pixelsPerSecond, Rect laneRect)
    {
        if (song.Bpm <= 0d || pixelsPerSecond <= 0d)
        {
            return;
        }

        var quarterDuration = TimeSpan.FromSeconds(60d / song.Bpm);
        if (quarterDuration <= TimeSpan.Zero)
        {
            return;
        }

        var visibleStart = currentTime + TimeSpan.FromSeconds((laneRect.Left - hitLineX) / pixelsPerSecond);
        var visibleEnd = currentTime + TimeSpan.FromSeconds((laneRect.Right - hitLineX) / pixelsPerSecond);
        var firstQuarter = Math.Max(0, (int)Math.Floor((visibleStart - song.Gap).TotalSeconds / quarterDuration.TotalSeconds) - 1);
        var lastQuarter = Math.Max(firstQuarter, (int)Math.Ceiling((visibleEnd - song.Gap).TotalSeconds / quarterDuration.TotalSeconds) + 1);
        var quarterPen = new Pen(new SolidColorBrush(Color.FromArgb(55, 255, 255, 255)), 1);

        for (var quarter = firstQuarter; quarter <= lastQuarter; quarter++)
        {
            var beatTime = song.Gap + TimeSpan.FromTicks(quarterDuration.Ticks * quarter);
            var x = GetTimelineX(beatTime, currentTime, hitLineX, pixelsPerSecond);
            if (x < laneRect.Left || x > laneRect.Right)
            {
                continue;
            }

            context.DrawLine(quarterPen, new Point(x, laneRect.Top), new Point(x, laneRect.Bottom));
        }
    }

    private static double GetTimelineX(TimeSpan timelineTime, TimeSpan currentTime, double hitLineX, double pixelsPerSecond)
    {
        return hitLineX + ((timelineTime - currentTime).TotalSeconds * pixelsPerSecond);
    }
}
