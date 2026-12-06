using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Lector.Core;

namespace Lector.Infrastructure.Windows;

public sealed class ForegroundWindowContextProvider : IApplicationContextProvider
{
    public CaptureSource GetCurrent()
    {
        var window = GetForegroundWindow();
        if (window == 0)
            return new CaptureSource(string.Empty, string.Empty);

        var title = new StringBuilder(1024);
        GetWindowText(window, title, title.Capacity);

        GetWindowThreadProcessId(window, out var processId);
        var app = string.Empty;
        if (processId != 0)
        {
            try
            {
                using var process = Process.GetProcessById(checked((int)processId));
                app = process.ProcessName;
            }
            catch (Exception exception) when (exception is ArgumentException or InvalidOperationException or Win32Exception)
            {
                // The foreground window can close or belong to a process that we cannot query.
            }
        }

        return new CaptureSource(app, title.ToString(), window);
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder text, int maximumLength);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint processId);
}
