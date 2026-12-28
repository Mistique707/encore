using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
namespace Encore;

/// The scaling of a window changes when it moves to another screen, and when a game changes the resolution. WPF then resizes the window in a way
/// that also brings it to the front, and takes the keyboard away from the game. This refuses just that, unless someone is using the window.
static class StayBack
{
    delegate nint Hook(int what, nint window, nint more);
    [DllImport("user32.dll")] static extern nint SetWindowsHookExW(int kind, Hook f, nint module, uint thread);
    [DllImport("user32.dll")] static extern nint CallNextHookEx(nint hook, int what, nint window, nint more);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(nint hook);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    public static void Attach(Window w)
    {
        const int cbt = 5, activate = 5; // a WH_CBT hook is asked before a window is activated (HCBT_ACTIVATE). This one only sees the thread of Encore's own windows.
        nint hook = 0, me = new WindowInteropHelper(w).Handle; var src = HwndSource.FromHwnd(me)!;
        Hook refuse = (what, window, more) => what == activate && window == me ? 1 : CallNextHookEx(hook, what, window, more);
        // This event comes right before WPF resizes the window, and the dispatcher gets to work again right after.
        src.DpiChanged += (_, _) =>
        {
            if (w.IsActive || hook != 0) return;
            hook = SetWindowsHookExW(cbt, refuse, 0, GetCurrentThreadId()); w.Dispatcher.BeginInvoke(DispatcherPriority.Send, () => { UnhookWindowsHookEx(hook); hook = 0; });
        };
    }
}
