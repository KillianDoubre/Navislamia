using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Navislamia.E2ETests.Infrastructure;

/// <summary>Ctrl+C in the console of a server, the way its owner stops it: a killed process saves nobody.</summary>
internal static class ConsoleSignal
{
    public static async Task InterruptAsync(Process process)
    {
        // The signal goes to a whole console, and the server has its own, without a window.
        FreeConsole();
        if (!AttachConsole((uint)process.Id)) throw new Win32Exception();
        SetConsoleCtrlHandler(IntPtr.Zero, true);
        try
        {
            if (!GenerateConsoleCtrlEvent(0, 0)) throw new Win32Exception();
            await Task.Delay(500);
        }
        finally
        {
            FreeConsole();
            SetConsoleCtrlHandler(IntPtr.Zero, false);
            AttachConsole(ParentProcess);
        }
    }

    /// <summary>
    /// A run started in the background ignores Ctrl+C, and its children with it: said before a server starts, it hears it.
    /// </summary>
    public static void LetChildrenHearIt()
    {
        if (OperatingSystem.IsWindows()) SetConsoleCtrlHandler(IntPtr.Zero, false);
    }

    private const uint ParentProcess = uint.MaxValue;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(uint process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool FreeConsole();

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetConsoleCtrlHandler(IntPtr handler, bool add);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GenerateConsoleCtrlEvent(uint signal, uint group);
}
