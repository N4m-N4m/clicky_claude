using System.Drawing;
using System.Text;
using Clicky.Capture;

namespace Clicky.Companion;

/// <summary>
/// What the user marked on screen before asking: pen strokes (visible in the
/// screenshot as red lines) and numbered selection boxes in physical desktop
/// pixels.
/// </summary>
public sealed record MarkupSummary(int StrokeCount, IReadOnlyList<Rectangle> Boxes)
{
    public bool IsEmpty => StrokeCount == 0 && Boxes.Count == 0;

    /// <summary>"2 drawings, 1 box" for the prompt box.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (StrokeCount > 0) parts.Add(StrokeCount == 1 ? "1 drawing" : $"{StrokeCount} drawings");
        if (Boxes.Count > 0) parts.Add(Boxes.Count == 1 ? "1 box" : $"{Boxes.Count} boxes");
        return string.Join(", ", parts);
    }
}

public static class MarkupContext
{
    /// <summary>
    /// The note added to the user's question so the model knows what the marks
    /// mean and where the boxes are, in each screenshot's own pixel space.
    /// </summary>
    public static string Describe(MarkupSummary markup, IReadOnlyList<CapturedScreen> screens)
    {
        if (markup.IsEmpty) return "";

        var sb = new StringBuilder("\n\n(before asking, the user marked up their screen to show what they mean. ");
        if (markup.StrokeCount > 0)
            sb.Append(markup.StrokeCount == 1
                ? "they drew 1 red pen mark, visible in the screenshot. "
                : $"they drew {markup.StrokeCount} red pen marks, visible in the screenshot. ");

        if (markup.Boxes.Count > 0)
        {
            sb.Append("they selected these areas with numbered red boxes: ");
            for (var i = 0; i < markup.Boxes.Count; i++)
            {
                var box = markup.Boxes[i];
                var located = ToScreenshotPixels(box, screens);
                sb.Append(located is { } l
                    ? $"box {i + 1} on screen {l.ScreenNumber} at x={l.Rect.X}, y={l.Rect.Y}, width={l.Rect.Width}, height={l.Rect.Height} pixels"
                    : $"box {i + 1} (off-screen)");
                sb.Append(i < markup.Boxes.Count - 1 ? "; " : ". ");
            }
        }

        sb.Append("when they say \"this\", \"here\" or \"that\", they mean what they marked.)");
        return sb.ToString();
    }

    /// <summary>Maps a physical desktop rectangle to the screenshot it falls on (the one it overlaps most).</summary>
    public static (int ScreenNumber, Rectangle Rect)? ToScreenshotPixels(Rectangle box, IReadOnlyList<CapturedScreen> screens)
    {
        var best = -1;
        long bestArea = 0;
        for (var i = 0; i < screens.Count; i++)
        {
            var overlap = Rectangle.Intersect(box, screens[i].DisplayBounds);
            long area = (long)Math.Max(0, overlap.Width) * Math.Max(0, overlap.Height);
            if (area > bestArea)
            {
                bestArea = area;
                best = i;
            }
        }
        if (best < 0) return null;

        var screen = screens[best];
        var clipped = Rectangle.Intersect(box, screen.DisplayBounds);
        var sx = (double)screen.ScreenshotPixelWidth / screen.DisplayBounds.Width;
        var sy = (double)screen.ScreenshotPixelHeight / screen.DisplayBounds.Height;
        var rect = new Rectangle(
            (int)Math.Round((clipped.X - screen.DisplayBounds.X) * sx),
            (int)Math.Round((clipped.Y - screen.DisplayBounds.Y) * sy),
            (int)Math.Round(clipped.Width * sx),
            (int)Math.Round(clipped.Height * sy));
        return (best + 1, rect);
    }

    /// <summary>Maps a physical desktop point to (screen number, screenshot pixel), for guide click reports.</summary>
    public static (int ScreenNumber, Point Pixel)? ToScreenshotPixels(Point point, IReadOnlyList<CapturedScreen> screens)
    {
        for (var i = 0; i < screens.Count; i++)
        {
            var b = screens[i].DisplayBounds;
            if (!b.Contains(point)) continue;
            var x = (int)Math.Round((point.X - b.X) * (double)screens[i].ScreenshotPixelWidth / b.Width);
            var y = (int)Math.Round((point.Y - b.Y) * (double)screens[i].ScreenshotPixelHeight / b.Height);
            return (i + 1, new Point(x, y));
        }
        return null;
    }
}
