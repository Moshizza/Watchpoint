using System.Globalization;

namespace Watchpoint.Integration.Simulator.Engine.Video;

/// <summary>
/// What a simulated camera sees: a horizon in twelve colours with a mark every ten degrees, a door straight ahead, somebody who walks past in the first
/// minute of every ten, and the name of the camera and the time (UTC) in the picture, so that a person and a test can tell what is shown.
/// </summary>
public static class TestScene
{
    private const string Letters = "0123456789:-CAM";

    // Three columns by five rows, from the top left.
    private static readonly string[] _glyphs =
    [
        "111101101101111", "010110010010111", "111001111100111", "111001111001111", "101101111001001", "111100111001111", "111100111101111", "111001001001001",
        "111101111101111", "111101111001111", "000010000010000", "000000111000000", "111100100100111", "111101111101101", "101111111101101",
    ];

    /// <summary>Whether somebody walks through the picture.</summary>
    /// <param name="at">The time.</param>
    /// <returns>Whether that is so.</returns>
    public static bool HasMotion(DateTimeOffset at) => at.UtcDateTime.Minute % 10 == 0;

    /// <summary>Draws the picture.</summary>
    /// <param name="frame">Gets the picture.</param>
    /// <param name="name">The name of the camera; only <c>CAM</c>, digits, <c>-</c> and <c>:</c> are drawn.</param>
    /// <param name="view">Where the camera looks.</param>
    /// <param name="at">The time in the picture.</param>
    public static void Draw(VideoFrame frame, string name, CameraView view, DateTimeOffset at)
    {
        ArgumentNullException.ThrowIfNull(frame);
        ArgumentNullException.ThrowIfNull(name);
        double? walker = HasMotion(at) ? -30 + (at.UtcDateTime.TimeOfDay.TotalSeconds % 60) : null;
        var perPixel = view.Angle / frame.Width;
        for (var y = 0; y < frame.Height; y++)
        {
            var up = view.Tilt - ((y - (frame.Height / 2)) * perPixel);
            for (var x = 0; x < frame.Width; x++)
            {
                var (luma, cb, cr) = Colour(new CameraView(view.Pan + ((x - (frame.Width / 2)) * perPixel), 0, 1).Normalized().Pan, up, walker);
                frame.Luma[(y * frame.Width) + x] = luma;
                if ((x & 1) == 0 && (y & 1) == 0)
                {
                    var colour = (y / 2 * (frame.Width / 2)) + (x / 2);
                    frame.Cb[colour] = cb;
                    frame.Cr[colour] = cr;
                }
            }
        }

        var size = Math.Max(1, frame.Width / 160);
        Write(frame, name.ToUpperInvariant(), size * 2, size * 2, size);
        Write(frame, at.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), size * 2, frame.Height - (size * 16), size);
        Write(frame, at.UtcDateTime.ToString("HH:mm:ss", CultureInfo.InvariantCulture), size * 2, frame.Height - (size * 8), size);
    }

    private static (byte Luma, byte Cb, byte Cr) Colour(double around, double up, double? walker)
    {
        if (walker is { } at && Math.Abs(around - at) < 1.5 && up is > -12 and < 0)
        {
            return (220, 90, 200);
        }

        if (Math.Abs(around) < 4 && up is > -12 and < 6)
        {
            return (90, 100, 150);
        }

        if (Math.Abs(up) < 0.4 || Math.Abs(around - (Math.Round(around / 10) * 10)) < 0.25)
        {
            return (30, 128, 128);
        }

        var hue = Math.Floor((around + 180) / 30) * Math.PI / 6;
        return ((byte)(up > 0 ? 170 : 110), (byte)(128 + (50 * Math.Cos(hue))), (byte)(128 + (50 * Math.Sin(hue))));
    }

    private static void Write(VideoFrame frame, string text, int left, int top, int size)
    {
        foreach (var letter in text)
        {
            var glyph = Letters.IndexOf(letter, StringComparison.Ordinal) is >= 0 and var index ? _glyphs[index] : null;
            for (var y = -1; y < 6; y++)
            {
                for (var x = -1; x < 4; x++)
                {
                    var lit = glyph is not null && x is >= 0 and < 3 && y is >= 0 and < 5 && glyph[(y * 3) + x] == '1';
                    Fill(frame, left + (x * size), top + (y * size), size, lit ? (byte)235 : (byte)16);
                }
            }

            left += 4 * size;
        }
    }

    private static void Fill(VideoFrame frame, int left, int top, int size, byte luma)
    {
        for (var y = Math.Max(0, top); y < Math.Min(frame.Height, top + size); y++)
        {
            for (var x = Math.Max(0, left); x < Math.Min(frame.Width, left + size); x++)
            {
                frame.Luma[(y * frame.Width) + x] = luma;
                frame.Cb[(y / 2 * (frame.Width / 2)) + (x / 2)] = 128;
                frame.Cr[(y / 2 * (frame.Width / 2)) + (x / 2)] = 128;
            }
        }
    }
}
