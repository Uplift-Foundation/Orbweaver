using System.Diagnostics.CodeAnalysis;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;

namespace Orbweaver
{
    // The real taskbar seam: window enumeration, a window's property store and
    // WM_SETICON, all Win32. Excluded from coverage because every line acts on
    // another process's live windows; its decisions are TaskbarIdentityRules and
    // TaskbarIdentityWatcher, both tested against a fake of ITaskbarShell, and
    // its behaviour was measured on a real Windows PC (CB-601, and the PR's
    // "Verified" section). Must be called from an STA thread.
    [ExcludeFromCodeCoverage]
    [SupportedOSPlatform("windows")]
    internal sealed class WindowsTaskbarShell : ITaskbarShell
    {
        private delegate bool EnumProc(IntPtr hwnd, IntPtr lParam);

        [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr lParam);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetClassName(IntPtr hwnd, StringBuilder text, int max);
        [DllImport("user32.dll")]
        private static extern IntPtr SendMessageTimeout(
            IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam, uint flags, uint timeoutMs, out IntPtr result);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern IntPtr LoadImage(IntPtr instance, string file, uint type, int cx, int cy, uint flags);
        [DllImport("kernel32.dll")] private static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
        [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr handle);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
        private static extern bool QueryFullProcessImageName(IntPtr process, uint flags, StringBuilder name, ref int size);
        [DllImport("shell32.dll")]
        private static extern int SHGetPropertyStoreForWindow(IntPtr hwnd, ref Guid riid, [MarshalAs(UnmanagedType.IUnknown)] out object store);
        [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant value);
        [DllImport("propsys.dll", CharSet = CharSet.Unicode)]
        private static extern int PropVariantToStringAlloc(ref PropVariant value, out IntPtr text);

        [StructLayout(LayoutKind.Sequential)]
        private struct PropertyKey { public Guid Format; public uint Id; }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct PropVariant
        {
            [FieldOffset(0)] public ushort Type;
            [FieldOffset(8)] public IntPtr Pointer;
        }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99")]
        private interface IPropertyStore
        {
            [PreserveSig] int GetCount(out uint count);
            [PreserveSig] int GetAt(uint index, out PropertyKey key);
            [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
            [PreserveSig] int SetValue(ref PropertyKey key, ref PropVariant value);
            [PreserveSig] int Commit();
        }

        [ComImport, Guid("56FDF344-FD6D-11d0-958A-006097C9A090"), ClassInterface(ClassInterfaceType.None)]
        private class TaskbarListClass { }

        [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
        private interface ITaskbarList
        {
            [PreserveSig] int HrInit();
            [PreserveSig] int AddTab(IntPtr hwnd);
            [PreserveSig] int DeleteTab(IntPtr hwnd);
        }

        private const ushort VtLpwstr = 31;
        private const uint WmSetIcon = 0x80;
        private const uint ImageIcon = 1;
        private const uint LrLoadFromFile = 0x10;
        private const uint QueryLimited = 0x1000;
        private const uint AbortIfHung = 0x0002;
        private const uint SendTimeoutMs = 1000;

        private static readonly Guid AppUserModel = new("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3");
        private static readonly Guid StoreIid = new("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99");

        // Icon handles per file, kept for the life of the process: the shell
        // keeps drawing a window's icon from them.
        private readonly Dictionary<string, (IntPtr Big, IntPtr Small)> _icons = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<ClaudeInstance> Instances() => WindowsProcessScan.Scan();

        public IReadOnlyList<TaskbarWindow> TopLevelWindows()
        {
            var found = new List<TaskbarWindow>();
            var name = new StringBuilder(64);

            EnumWindows((hwnd, _) =>
            {
                name.Clear();
                GetClassName(hwnd, name, name.Capacity);
                if (name.ToString() != TaskbarIdentityRules.WindowClass) return true;

                GetWindowThreadProcessId(hwnd, out var pid);
                found.Add(new TaskbarWindow(hwnd.ToInt64(), (int)pid, name.ToString(), IsWindowVisible(hwnd)));
                return true;
            }, IntPtr.Zero);

            return found;
        }

        public string? ExecutablePath(int pid)
        {
            var process = OpenProcess(QueryLimited, false, pid);
            if (process == IntPtr.Zero) return null;

            try
            {
                var text = new StringBuilder(1024);
                var size = text.Capacity;
                return QueryFullProcessImageName(process, 0, text, ref size) ? text.ToString() : null;
            }
            finally { CloseHandle(process); }
        }

        private static IPropertyStore? StoreFor(long handle)
        {
            var iid = StoreIid;
            return SHGetPropertyStoreForWindow(new IntPtr(handle), ref iid, out var store) == 0
                ? store as IPropertyStore : null;
        }

        public string? ReadAumid(long handle) => ReadString(handle, 5);

        public string? ReadIconResource(long handle) => ReadString(handle, 3);

        private static string? ReadString(long handle, uint id)
        {
            var store = StoreFor(handle);
            if (store is null) return null;

            var key = new PropertyKey { Format = AppUserModel, Id = id };
            if (store.GetValue(ref key, out var value) != 0) return null;

            try
            {
                if (value.Type != VtLpwstr) return null;
                if (PropVariantToStringAlloc(ref value, out var text) != 0) return null;
                try { return Marshal.PtrToStringUni(text); }
                finally { Marshal.FreeCoTaskMem(text); }
            }
            finally { PropVariantClear(ref value); }
        }

        public bool RefreshButton(long handle)
        {
            var list = (ITaskbarList)new TaskbarListClass();
            if (list.HrInit() != 0) return false;

            var hwnd = new IntPtr(handle);
            return list.DeleteTab(hwnd) == 0 && list.AddTab(hwnd) == 0;
        }

        public bool WriteIdentity(long handle, TaskbarIdentity identity)
        {
            var store = StoreFor(handle);
            if (store is null) return false;

            // ids from System.AppUserModel: 5 ID, 2 RelaunchCommand,
            // 3 RelaunchIconResource, 4 RelaunchDisplayNameResource.
            var writes = new List<(uint Id, string Text)>
            {
                (5, identity.Aumid),
                (2, identity.RelaunchCommand),
                (4, identity.DisplayName)
            };
            if (identity.IconPath is { } icon) writes.Add((3, icon + ",0"));

            foreach (var (id, text) in writes)
            {
                var key = new PropertyKey { Format = AppUserModel, Id = id };
                var value = new PropVariant { Type = VtLpwstr, Pointer = Marshal.StringToCoTaskMemUni(text) };
                var hr = store.SetValue(ref key, ref value);
                PropVariantClear(ref value);
                if (hr != 0) return false;
            }

            return store.Commit() == 0;
        }

        public bool SetIcon(long handle, string iconPath)
        {
            if (!_icons.TryGetValue(iconPath, out var pair))
            {
                var big = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 32, 32, LrLoadFromFile);
                var small = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 16, 16, LrLoadFromFile);
                if (big == IntPtr.Zero || small == IntPtr.Zero) return false;
                pair = (big, small);
                _icons[iconPath] = pair;
            }

            // A hung window must not park the watcher for every other profile:
            // give up after a second (SMTO_ABORTIFHUNG skips one already known
            // to be hung) and let the next tick retry.
            var hwnd = new IntPtr(handle);
            return SendMessageTimeout(hwnd, WmSetIcon, new IntPtr(1), pair.Big, AbortIfHung, SendTimeoutMs, out _) != IntPtr.Zero
                && SendMessageTimeout(hwnd, WmSetIcon, IntPtr.Zero, pair.Small, AbortIfHung, SendTimeoutMs, out _) != IntPtr.Zero;
        }
    }
}
