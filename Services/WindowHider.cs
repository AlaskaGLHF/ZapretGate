using System.Diagnostics;
using System.Runtime.InteropServices;

namespace ZapretGate.Services;

public static class WindowHider
{
    private const int SW_HIDE = 0;

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    public static void HideProcessWindows(params string[] processNames)
    {
        foreach (var processName in processNames)
        {
            Process[] processes;
            try
            {
                processes = Process.GetProcessesByName(processName);
            }
            catch
            {
                continue;
            }

            foreach (var proc in processes)
            {
                try
                {
                    if (proc.MainWindowHandle != IntPtr.Zero)
                    {
                        ShowWindow(proc.MainWindowHandle, SW_HIDE);
                    }
                }
                catch
                {
                    // ignored
                }
                finally
                {
                    proc.Dispose(); // ← обязательно, иначе утечка хэндлов
                }
            }
        }
    }
}