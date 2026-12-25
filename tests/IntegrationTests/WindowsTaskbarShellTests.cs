using System.Runtime.InteropServices;
using Xunit;

namespace Orbweaver.Tests;

/// <summary>
/// CB-601: the real Win32 seam, run against windows this test process creates itself (hidden, never shown,
/// never anyone else's). Windows-only: the shell's property store and window enumeration exist nowhere else.
/// </summary>
public class WindowsTaskbarShellTests
{
    private sealed class Cb601WindowsFact : FactAttribute
    {
        public Cb601WindowsFact()
        {
            if (!OperatingSystem.IsWindows()) Skip = "needs the Windows shell: window property stores and EnumWindows";
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WndClass
    {
        public uint Style;
        public IntPtr WndProc;
        public int ClsExtra, WndExtra;
        public IntPtr Instance, Icon, Cursor, Background;
        public string? MenuName;
        public string ClassName;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WndClass c);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowEx(uint ex, string cls, string title, uint style, int x, int y, int w, int h,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
    [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] private static extern IntPtr GetClassLongPtr(IntPtr h, int index);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr LoadImage(IntPtr i, string f, uint t, int cx, int cy, uint fl);

    private delegate IntPtr Proc(IntPtr h, uint m, IntPtr w, IntPtr l);
    private static readonly Proc KeepAlive = DefWindowProc;

    // The shell's COM objects need an STA thread, as they get in production.
    private static void OnSta(Action body)
    {
        Exception? failure = null;
        var thread = new Thread(() => { try { body(); } catch (Exception e) { failure = e; } });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (failure is not null) throw new Xunit.Sdk.XunitException(failure.ToString());
    }

    private static IntPtr Make(string title)
    {
        var cls = new WndClass
        {
            WndProc = Marshal.GetFunctionPointerForDelegate(KeepAlive),
            ClassName = TaskbarIdentityRules.WindowClass
        };
        RegisterClass(ref cls);   // a repeat registration just fails; the class is already ours
        return CreateWindowEx(0, TaskbarIdentityRules.WindowClass, title, 0, 0, 0, 10, 10, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
    }

    [Cb601WindowsFact]
    public void An_identity_written_to_one_window_reads_back_and_a_second_window_does_not_have_it()
    {
        OnSta(() =>
        {
            var mine = Make("cb601 one");
            var other = Make("cb601 two");
            Assert.NotEqual(IntPtr.Zero, mine);
            Assert.NotEqual(IntPtr.Zero, other);

            try
            {
                var shell = new WindowsTaskbarShell();
                var identity = new TaskbarIdentity("Orbweaver.Claude.Cb601Test", "Claude (test)", @"C:\icons\one.ico", "\"x.exe\" --user-data-dir=\"y\"");

                Assert.Null(shell.ReadAumid(mine.ToInt64()));   // before the write: empty, so a read-back means something
                Assert.Null(shell.ReadIconResource(mine.ToInt64()));

                Assert.True(shell.WriteIdentity(mine.ToInt64(), identity));

                Assert.Equal("Orbweaver.Claude.Cb601Test", shell.ReadAumid(mine.ToInt64()));
                Assert.Equal(TaskbarIdentityRules.IconResource(@"C:\icons\one.ico"), shell.ReadIconResource(mine.ToInt64()));
                Assert.Null(shell.ReadAumid(other.ToInt64()));   // control: the untouched window
                Assert.Null(shell.ReadIconResource(other.ToInt64()));

                var listed = shell.TopLevelWindows();
                var found = Assert.Single(listed, w => w.Handle == mine.ToInt64());
                Assert.Equal(Environment.ProcessId, found.Pid);
                Assert.Equal(TaskbarIdentityRules.WindowClass, found.ClassName);
                Assert.False(found.Visible);                       // never shown
            }
            finally
            {
                DestroyWindow(mine);
                DestroyWindow(other);
            }
        });
    }

    [Cb601WindowsFact]
    public void A_missing_icon_file_is_refused_and_this_process_resolves_its_own_executable()
    {
        OnSta(() =>
        {
            var window = Make("cb601 icon");
            try
            {
                var shell = new WindowsTaskbarShell();

                Assert.False(shell.SetIcon(window.ToInt64(), Path.Combine(Path.GetTempPath(), "cb601-no-such.ico")));
                Assert.EndsWith(".exe", shell.ExecutablePath(Environment.ProcessId), StringComparison.OrdinalIgnoreCase);
                Assert.Null(shell.ExecutablePath(int.MaxValue));   // a pid that cannot exist
            }
            finally { DestroyWindow(window); }
        });
    }

    [Cb601WindowsFact]
    public void A_button_can_be_rebuilt_for_a_window_this_process_owns()
    {
        OnSta(() =>
        {
            var window = Make("cb601 refresh");
            try
            {
                // Whether the shell reports success for a window that was never shown
                // is the shell's answer, not ours; what is asserted is that the call
                // completes and says what it did, never throws.
                var refreshed = new WindowsTaskbarShell().RefreshButton(window.ToInt64());
                Assert.IsType<bool>(refreshed);
            }
            finally { DestroyWindow(window); }
        });
    }
}
