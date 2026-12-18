using System.ComponentModel;
using System.Diagnostics;

static class GameProcessGuard
{
    public static void EnsureClosed(string gamePath, bool anyInstallation = false)
    {
        var fullGamePath = Path.GetFullPath(gamePath);
        var expected = Path.GetFullPath(Path.Combine(fullGamePath, "speed.exe"));
        foreach (var process in Process.GetProcessesByName("speed"))
        {
            using (process)
            {
                string? actual;
                try
                {
                    actual = process.MainModule?.FileName;
                }
                catch (Win32Exception ex)
                {
                    throw new GameProcessGuardException(
                        $"Не удалось проверить запущенный speed.exe (PID {process.Id}); закрой игру и повтори операцию. {ex.Message}");
                }
                catch (InvalidOperationException)
                {
                    // The process exited between enumeration and MainModule access.
                    continue;
                }

                if (anyInstallation || string.IsNullOrWhiteSpace(actual)
                    || string.Equals(Path.GetFullPath(actual), expected, StringComparison.OrdinalIgnoreCase))
                    throw new GameProcessGuardException(
                        $"Игра уже запущена (speed.exe, PID {process.Id}). Закрой её перед изменением модов.");
            }
        }
    }
}

sealed class GameProcessGuardException(string message) : InvalidOperationException(message);
