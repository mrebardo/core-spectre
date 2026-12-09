using System;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;

namespace CoreSpectre.Services;

/// <summary>
/// After a tweak changed the registry, asks Windows to pick the change up right away
/// (so mouse, menus and sticky keys do not need a sign-out) and can restart File Explorer.
/// Every call here is best-effort: the registry change has already happened.
/// </summary>
public static class TweakSystemNotifier
{
    private const uint SpiSetMouse = 0x0004;
    private const uint SpiSetStickyKeys = 0x003B;
    private const uint SpiSetMenuShowDelay = 0x006B;
    private const uint SpifUpdateIniFile = 0x01;
    private const uint SpifSendChange = 0x02;

    private const int ShcneAssocChanged = 0x08000000;
    private const uint ShcnfFlush = 0x1000;
    private const uint WmSettingChange = 0x001A;
    private const uint SmtoAbortIfHung = 0x0002;
    private static readonly IntPtr HwndBroadcast = new IntPtr(0xFFFF);

    [StructLayout(LayoutKind.Sequential)]
    private struct StickyKeys
    {
        public uint CbSize;
        public uint DwFlags;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, int[] pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, ref StickyKeys pvParam, uint fWinIni);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SystemParametersInfo(uint uiAction, uint uiParam, IntPtr pvParam, uint fWinIni);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam, uint flags, uint timeout, out UIntPtr result);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr FindWindow(string className, string? windowName);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>The same message Windows sends for "Exit Explorer": Explorer saves icon positions and closes cleanly.</summary>
    private const uint WmExitExplorer = 0x05B4;

    /// <summary>Tells Windows about the change made by <paramref name="tweak"/>.</summary>
    public static void Notify(TweakDefinition tweak)
    {
        var registry = new CurrentUserRegistryStore();
        switch (tweak.Id)
        {
            case "mouse-accel":
                ApplyMouse(registry);
                break;
            case "sticky-keys":
                ApplyStickyKeys(registry);
                break;
            case "menu-delay":
                ApplyMenuDelay(registry);
                break;
            case "file-extensions":
            case "hidden-files":
                RefreshShell();
                break;
        }
    }

    /// <summary>
    /// Restarts the Windows shell (taskbar + desktop) the way Windows itself does it:
    /// ask the shell to exit cleanly (so it saves desktop icon positions), then start it again.
    /// Only the process that owns the taskbar is touched, and a second shell is never started
    /// while one is already coming up.
    /// </summary>
    public static void RestartExplorer()
    {
        IntPtr taskbar = FindWindow("Shell_TrayWnd", null);
        uint shellPid = 0;
        if (taskbar != IntPtr.Zero) GetWindowThreadProcessId(taskbar, out shellPid);

        bool exitedCleanly = false;
        if (taskbar != IntPtr.Zero && shellPid != 0)
        {
            PostMessage(taskbar, WmExitExplorer, IntPtr.Zero, IntPtr.Zero);
            exitedCleanly = WaitForProcessExit((int)shellPid, 10000);

            if (!exitedCleanly)
            {
                // The shell did not react: end just that process and let Windows bring it back.
                TryKill((int)shellPid);
                WaitForProcessExit((int)shellPid, 5000);
            }
        }

        if (exitedCleanly)
        {
            // A clean exit is not "a crash", so Windows will not restart the shell: start it ourselves.
            if (!IsShellRunning())
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            }
        }
        else
        {
            // After a forced end Windows restarts the shell by itself; on a slow PC that can take a while.
            // Start one by hand only if nothing came back, otherwise two shells fight and the taskbar breaks.
            if (!WaitForShell(20000))
            {
                Process.Start(new ProcessStartInfo("explorer.exe") { UseShellExecute = true });
            }
        }

        if (!WaitForShell(20000))
        {
            throw new InvalidOperationException(
                "The taskbar did not come back in time. Press Ctrl+Shift+Esc, choose File > Run new task and type explorer.exe.");
        }
    }

    private static bool IsShellRunning() => FindWindow("Shell_TrayWnd", null) != IntPtr.Zero;

    private static bool WaitForShell(int timeoutMs)
    {
        int waited = 0;
        while (waited < timeoutMs)
        {
            if (IsShellRunning()) return true;
            Thread.Sleep(250);
            waited += 250;
        }
        return IsShellRunning();
    }

    private static bool WaitForProcessExit(int pid, int timeoutMs)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            return process.WaitForExit(timeoutMs);
        }
        catch (ArgumentException)
        {
            return true; // already gone
        }
        catch (InvalidOperationException)
        {
            return true;
        }
    }

    private static void TryKill(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            process.Kill();
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException)
        {
            // Already gone or not ours.
        }
    }

    private static void RefreshShell()
    {
        SHChangeNotify(ShcneAssocChanged, ShcnfFlush, IntPtr.Zero, IntPtr.Zero);
        SendMessageTimeout(HwndBroadcast, WmSettingChange, UIntPtr.Zero, "ShellState", SmtoAbortIfHung, 2000, out _);
    }

    private static void ApplyMouse(IRegistryStore registry)
    {
        const string key = @"Control Panel\Mouse";
        if (!TryReadInt(registry, key, "MouseThreshold1", out int threshold1)) return;
        if (!TryReadInt(registry, key, "MouseThreshold2", out int threshold2)) return;
        if (!TryReadInt(registry, key, "MouseSpeed", out int speed)) return;

        int[] mouse = { threshold1, threshold2, speed };
        SystemParametersInfo(SpiSetMouse, 0, mouse, SpifUpdateIniFile | SpifSendChange);
    }

    private static void ApplyStickyKeys(IRegistryStore registry)
    {
        if (!TryReadInt(registry, @"Control Panel\Accessibility\StickyKeys", "Flags", out int flags)) return;

        var sticky = new StickyKeys { CbSize = (uint)Marshal.SizeOf<StickyKeys>(), DwFlags = (uint)flags };
        SystemParametersInfo(SpiSetStickyKeys, sticky.CbSize, ref sticky, SpifUpdateIniFile | SpifSendChange);
    }

    private static void ApplyMenuDelay(IRegistryStore registry)
    {
        if (!TryReadInt(registry, @"Control Panel\Desktop", "MenuShowDelay", out int delay)) return;
        if (delay < 0) return;

        SystemParametersInfo(SpiSetMenuShowDelay, (uint)delay, IntPtr.Zero, SpifUpdateIniFile | SpifSendChange);
    }

    private static bool TryReadInt(IRegistryStore registry, string subKey, string name, out int result)
    {
        result = 0;
        if (!registry.TryGetValue(subKey, name, out object? value, out _) || value == null) return false;
        if (value is int number)
        {
            result = number;
            return true;
        }

        if (value is string text)
        {
            return int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
        }

        return false;
    }
}
