// WinwsProcessHelper.cs
using System.Diagnostics;

namespace ZapretGate.Services;

internal static class WinwsProcessHelper
{
    public static readonly string[] ProcessNames = { "winws2", "winws" };

    public static bool IsAnyRunning()
    {
        var processes = ProcessNames
            .SelectMany(Process.GetProcessesByName)
            .ToArray();

        try
        {
            return processes.Length > 0;
        }
        finally
        {
            foreach (var p in processes) p.Dispose();
        }
    }

    public static void KillAll()
    {
        foreach (var name in ProcessNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(name);
            }
            catch
            {
                continue;
            }

            foreach (var proc in processes)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    proc.WaitForExit(500);
                }
                catch
                {
                    // процесс уже завершился или нет прав — игнорируем
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
    }
}