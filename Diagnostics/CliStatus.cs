using System.IO;
using System.Text.Json;
using LunaDesktop.State;

namespace LunaDesktop.Diagnostics;

internal static class CliStatus
{
    internal static int Run(string? stateDirectory, bool restorePreview = false)
    {
        try
        {
            var directory = stateDirectory ?? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "11toXP");
            var journal = new ThemeJournal(Path.GetFullPath(directory));
            var state = journal.Load();
            var previewRollbackPending = journal.HasPreviewTrayRollback();
            if (restorePreview)
            {
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    dryRun = true,
                    recordedPhase = state?.Phase.ToString().ToLowerInvariant(),
                    taskbar = state?.OriginalAutoHide is not null || previewRollbackPending,
                    signIn = state?.StartupCommand is not null,
                    appearance = state?.Appearance is not null,
                    wallpaper = state?.Wallpaper is not null || state?.WallpaperRestorePending == true
                }));
                return 0;
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                windowsBuild = Environment.OSVersion.Version.Build,
                recordedPhase = state?.Phase.ToString().ToLowerInvariant(),
                previewRollbackPending,
                wallpaperRestorePending = state?.WallpaperRestorePending == true
            }));
            return 0;
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException or
            JsonException or ArgumentException or NotSupportedException)
        {
            // Do not print recovery data or expand paths into diagnostics.
            Console.Error.WriteLine("11toXP: Could not read the saved recovery status.");
            return 1;
        }
    }
}
