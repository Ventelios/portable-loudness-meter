using System;
using System.Globalization;
using System.IO;

namespace LoudnessMeter.UI;

/// <summary>Tiny settings store next to the user profile so the portable exe stays read-only.</summary>
internal static class Settings
{
    private static string Directory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LoudnessMeter");

    private static string ThemePath => Path.Combine(Directory, "theme.txt");

    private static string SizePath => Path.Combine(Directory, "window.txt");

    public static string ReadTheme()
    {
        try
        {
            return File.Exists(ThemePath) ? File.ReadAllText(ThemePath).Trim() : "system";
        }
        catch
        {
            return "system";
        }
    }

    public static void WriteTheme(string value) => Write(ThemePath, value);

    /// <summary>
    /// Last expanded window placement in DIPs. Position is null when an older build only
    /// stored the size ("920x720" rather than "920,720,120,80").
    /// </summary>
    public static (double Width, double Height, double? X, double? Y)? ReadWindow()
    {
        try
        {
            if (!File.Exists(SizePath)) return null;

            string[] parts = File.ReadAllText(SizePath).Trim()
                .Split(new[] { 'x', ',' }, StringSplitOptions.RemoveEmptyEntries);

            if (parts.Length < 2) return null;

            if (!TryParse(parts[0], out double width)) return null;
            if (!TryParse(parts[1], out double height)) return null;

            double? x = null;
            double? y = null;
            if (parts.Length >= 4 && TryParse(parts[2], out double px) && TryParse(parts[3], out double py))
            {
                x = px;
                y = py;
            }

            if (width < 200 || height < 120 || width > 20000 || height > 20000) return null;

            return (width, height, x, y);
        }
        catch
        {
            return null;
        }
    }

    public static void WriteWindow(double width, double height, double x, double y) =>
        Write(SizePath, string.Create(CultureInfo.InvariantCulture, $"{width:0},{height:0},{x:0},{y:0}"));

    private static bool TryParse(string value, out double result) =>
        double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out result);

    private static void Write(string path, string value)
    {
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(path, value);
        }
        catch
        {
            // Non-fatal: the preference just will not persist.
        }
    }
}
