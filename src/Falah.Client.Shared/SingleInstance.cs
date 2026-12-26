using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Falah.Client.Windowing;

/// <summary>
/// Owner, 2026-12-26: «لما ابلكيشن يفتح ويجى يدوس عليه، حاليا بيفتح واحد تانى - مش عايزه يتفتح، يقوله فى واحد مفتوح». One copy of
/// each station per Windows session: a second start says the program is already open, brings the open one to the front and
/// ends before it touches anything (two copies would also share one queue of unfinished money commands on disk). The till and
/// the call center have their own names, so a computer that runs both keeps both. Windows releases the name when the first
/// copy ends, even if it ends by a crash.
/// </summary>
public sealed class SingleInstance : IDisposable
{
    public const string CashierKey = "Falah.Station.Cashier";
    public const string CallCenterKey = "Falah.Station.CallCenter";

    private readonly Mutex _mutex;

    private SingleInstance(Mutex mutex, bool isFirst) { _mutex = mutex; IsFirst = isFirst; }

    /// <summary>Whether no other copy held the name when this one started.</summary>
    public bool IsFirst { get; }

    /// <summary>Claims the name for this session ("Local\"). Keep the result for the life of the program.</summary>
    public static SingleInstance Claim(string key)
    {
        var mutex = new Mutex(initiallyOwned: false, $@"Local\{key}", out var createdNew);
        return new SingleInstance(mutex, createdNew);
    }

    public void Dispose() => _mutex.Dispose();

    /// <summary>Says the program is already open, then brings the open copy to the front (after the message, so the full-screen
    /// window does not cover it).</summary>
    public static void TellAlreadyOpen(string message)
    {
        MessageBoxW(IntPtr.Zero, message, "فالح أبو العنبه",
            MbIconInformation | MbSetForeground | MbTopMost | MbRight | MbRtlReading);
        BringOtherCopyToFront();
    }

    private static void BringOtherCopyToFront()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            foreach (var other in Process.GetProcessesByName(self.ProcessName))
            {
                using (other)
                {
                    if (other.Id == self.Id || other.MainWindowHandle == IntPtr.Zero) continue;
                    var window = other.MainWindowHandle;
                    // A station put in the taskbar by «تصغير» comes back; its own Activated handler restores full screen.
                    ShowWindow(window, IsIconic(window) ? SwRestore : SwShow);
                    SetForegroundWindow(window);
                    return;
                }
            }
        }
        catch (InvalidOperationException) { }            // the other copy ended meanwhile
        catch (System.ComponentModel.Win32Exception) { }  // not allowed to read it: the message was still shown
    }

    private const uint MbIconInformation = 0x40, MbSetForeground = 0x10000, MbTopMost = 0x40000, MbRight = 0x80000, MbRtlReading = 0x100000;
    private const int SwShow = 5, SwRestore = 9;

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr owner, string text, string caption, uint type);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);
}
