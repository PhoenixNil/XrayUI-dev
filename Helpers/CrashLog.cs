using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace XrayUI.Helpers
{
    /// <summary>
    /// Append-only lifecycle log for working out why the app disappeared. Each main instance
    /// writes START, then at most one of EXIT (an orderly path, with its reason) or CRASH (an
    /// unhandled managed exception). A START followed directly by another START means the
    /// process ended without running either: terminated from outside (security software,
    /// taskkill, "End process tree"), a native crash that skipped the managed handlers, or the
    /// OS going down without notice (forced shutdown, power loss). The Application and System
    /// event logs around that time tell these apart.
    /// Diagnostic only: English literals, no .resw, and it never throws.
    /// </summary>
    public static class CrashLog
    {
        private const long MaxBytes = 512 * 1024;
        private static readonly Lock Gate = new();

        public static void Start()
        {
            var args = Environment.GetCommandLineArgs().Skip(1);
            Append($"START v{AppVersion.Current} admin={IsAdministrator()} args=[{string.Join(' ', args)}]");
        }

        public static void Exit(string reason) => Append($"EXIT {reason}");

        /// <param name="message">WinUI's own message, which can carry the original error text
        /// when the re-thrown Exception has lost it.</param>
        public static void Crash(string source, Exception? exception, string? message = null, bool? isTerminating = null)
        {
            string entry;
            try
            {
                var sb = new StringBuilder();
                sb.Append("CRASH ").Append(source);
                if (isTerminating is { } terminating)
                    sb.Append(" terminating=").Append(terminating);
                if (!string.IsNullOrEmpty(message))
                    sb.AppendLine().Append("  message: ").Append(message);
                if (exception is not null)
                {
                    sb.AppendLine().Append("  hresult: 0x").Append(exception.HResult.ToString("X8", CultureInfo.InvariantCulture));
                    sb.AppendLine().Append(exception);
                }
                entry = sb.ToString();
            }
            catch
            {
                // An exception's own ToString can throw, and the XAML handler must still go on
                // to clear the system proxy after this call.
                entry = $"CRASH {source} (details could not be formatted)";
            }
            Append(entry);
        }

        private static void Append(string entry)
        {
            try
            {
                var line = string.Create(CultureInfo.InvariantCulture,
                    $"{DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss.fff zzz} [pid {Environment.ProcessId}] {entry}{Environment.NewLine}");
                lock (Gate)
                {
                    Directory.CreateDirectory(AppPaths.LocalAppDataDir);
                    var info = new FileInfo(AppPaths.LifecycleLogPath);
                    if (info.Exists && info.Length > MaxBytes)
                        File.Move(AppPaths.LifecycleLogPath, AppPaths.LifecycleLogOldPath, overwrite: true);
                    File.AppendAllText(AppPaths.LifecycleLogPath, line);
                }
            }
            catch
            {
                // Logging must never be the reason the app goes down, least of all mid-crash.
            }
        }

        private static bool? IsAdministrator()
        {
            try { return AdminHelper.IsAdministrator(); }
            catch { return null; }
        }
    }
}
