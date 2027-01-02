using System.IO;
using System.Text.Json;
using System.Windows;

namespace AboEzzatReceiver.Windows;

/// <summary>
/// Persists a safe, user-selected desktop window placement independently from
/// the temporary borderless fullscreen mode used during media playback.
/// </summary>
internal static class WindowPlacementStore
{
    private const int SchemaVersion = 1;
    private sealed record Placement(int Version, double Left, double Top, double Width, double Height, bool Maximized);

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AboEzzatTV", "window-placement.json");

    public static void Restore(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        try
        {
            if (!File.Exists(FilePath)) return;
            var saved = JsonSerializer.Deserialize<Placement>(File.ReadAllText(FilePath));
            if (saved is null || saved.Version != SchemaVersion) return;
            if (!double.IsFinite(saved.Left) || !double.IsFinite(saved.Top)
                || !double.IsFinite(saved.Width) || !double.IsFinite(saved.Height)
                || saved.Width <= 0 || saved.Height <= 0) return;

            Rect area = SystemParameters.WorkArea;
            double minWidth = Math.Min(window.MinWidth, area.Width);
            double minHeight = Math.Min(window.MinHeight, area.Height);
            double width = Math.Clamp(saved.Width, minWidth, area.Width);
            double height = Math.Clamp(saved.Height, minHeight, area.Height);

            // Keep a visible title-bar-sized portion on screen after monitor changes.
            double visibleX = Math.Min(96, width);
            double visibleY = Math.Min(48, height);
            double left = Math.Clamp(saved.Left, area.Left - width + visibleX, area.Right - visibleX);
            double top = Math.Clamp(saved.Top, area.Top, area.Bottom - visibleY);

            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Width = width;
            window.Height = height;
            window.Left = left;
            window.Top = top;
            window.WindowState = saved.Maximized ? WindowState.Maximized : WindowState.Normal;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Window placement restore skipped: " + ex.Message);
        }
    }

    public static void Save(Window window)
    {
        ArgumentNullException.ThrowIfNull(window);
        try
        {
            Rect bounds = window.WindowState == WindowState.Normal
                ? new Rect(window.Left, window.Top, window.ActualWidth, window.ActualHeight)
                : window.RestoreBounds;
            if (bounds.Width <= 0 || bounds.Height <= 0
                || !double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top)
                || !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height)) return;

            string directory = Path.GetDirectoryName(FilePath)!;
            Directory.CreateDirectory(directory);
            string temporary = FilePath + ".tmp";
            var placement = new Placement(
                SchemaVersion, bounds.Left, bounds.Top, bounds.Width, bounds.Height,
                window.WindowState == WindowState.Maximized);
            File.WriteAllText(temporary, JsonSerializer.Serialize(placement));
            File.Move(temporary, FilePath, true);
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine("Window placement save skipped: " + ex.Message);
        }
    }
}
