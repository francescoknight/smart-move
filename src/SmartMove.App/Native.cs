using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace SmartMove.App;

static class Log
{
    static readonly object L = new();
    public static string PathFile => System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "SmartMove", "log.txt");
    public static void Write(string m)
    {
        try
        {
            lock (L)
            {
                Directory.CreateDirectory(System.IO.Path.GetDirectoryName(PathFile)!);
                var fi = new FileInfo(PathFile); if (fi.Exists && fi.Length > 200_000) fi.Delete();
                File.AppendAllText(PathFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {m}{Environment.NewLine}");
            }
        }
        catch { }
    }
}

/// <summary>Intercetta Ctrl+V in Esplora file. La callback fa solo controlli veloci e posta il lavoro altrove.</summary>
sealed class KeyboardHook : IDisposable
{
    const int WH_KEYBOARD_LL = 13, WM_KEYDOWN = 0x100, WM_SYSKEYDOWN = 0x104;
    const int VK_V = 0x56, VK_CONTROL = 0x11, VK_SHIFT = 0x10, VK_MENU = 0x12;
    const uint CF_HDROP = 15;
    public static readonly UIntPtr Marker = (UIntPtr)0x534D5645; // "SMVE": tasti iniettati da noi, da lasciar passare

    delegate IntPtr HookProc(int code, IntPtr w, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct KBD { public uint vk, scan, flags, time; public UIntPtr extra; }
    [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO { public int cbSize, flags; public IntPtr active, focus, capture, menuOwner, moveSize, caret; public int l, t, r, b; }
    [StructLayout(LayoutKind.Sequential)] struct INPUT { public uint type; public KI ki; public long pad; }
    [StructLayout(LayoutKind.Sequential)] struct KI { public ushort vk, scan; public uint flags, time; public UIntPtr extra; }

    [DllImport("user32.dll", SetLastError = true)] static extern IntPtr SetWindowsHookEx(int id, HookProc p, IntPtr mod, uint tid);
    [DllImport("user32.dll")] static extern bool UnhookWindowsHookEx(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr CallNextHookEx(IntPtr h, int c, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern short GetAsyncKeyState(int vk);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO i);
    [DllImport("user32.dll")] static extern bool IsClipboardFormatAvailable(uint f);
    [DllImport("user32.dll")] static extern uint SendInput(uint n, INPUT[] i, int size);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? n);

    readonly HookProc _proc; IntPtr _h;
    public volatile bool Enabled = true;
    public volatile bool InterceptCopy = true;   // false = la copia (Ctrl+C → Ctrl+V) resta a Windows
    public event Action<IntPtr>? PasteRequested;   // chiamato su thread del pool, mai nella callback

    public KeyboardHook()
    {
        _proc = Callback;
        using var m = Process.GetCurrentProcess().MainModule!;
        _h = SetWindowsHookEx(WH_KEYBOARD_LL, _proc, GetModuleHandle(m.ModuleName), 0);
        Log.Write(_h == IntPtr.Zero ? $"HOOK tastiera NON installato (errore {Marshal.GetLastWin32Error()})" : "HOOK tastiera installato");
    }

    IntPtr Callback(int code, IntPtr w, IntPtr l)
    {
        try
        {
            if (code >= 0 && Enabled && (w == (IntPtr)WM_KEYDOWN) )
            {
                var k = Marshal.PtrToStructure<KBD>(l);
                if (k.vk == VK_V && k.extra != Marker
                    && (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0 && (GetAsyncKeyState(VK_SHIFT) & 0x8000) == 0 && (GetAsyncKeyState(VK_MENU) & 0x8000) == 0
                    )
                {
                    bool handle = ShouldHandle(out var hwnd, out var why);
                    ThreadPool.QueueUserWorkItem(_ => Log.Write("Ctrl+V: " + (handle ? "intercettato" : "lasciato a Esplora (" + why + ")")));
                    if (handle)
                    {
                        ThreadPool.QueueUserWorkItem(_ => PasteRequested?.Invoke(hwnd));
                        return (IntPtr)1;   // inghiotte Ctrl+V: lo incolla Smart Move
                    }
                }
            }
        }
        catch { }
        return CallNextHookEx(_h, code, w, l);
    }

    bool ShouldHandle(out IntPtr hwnd, out string why)
    {
        why = "";
        hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero) { why = "nessuna finestra attiva"; return false; }
        var sb = new StringBuilder(64); GetClassName(hwnd, sb, 64);
        var cls = sb.ToString();
        if (cls != "CabinetWClass" && cls != "Progman" && cls != "WorkerW") { why = "finestra attiva non è Esplora: " + cls; return false; }
        var tid = GetWindowThreadProcessId(hwnd, out _);
        var gi = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (GetGUIThreadInfo(tid, ref gi) && gi.focus != IntPtr.Zero)
        {
            var f = new StringBuilder(64); GetClassName(gi.focus, f, 64);
            var fc = f.ToString();
            if (fc.Contains("Edit", StringComparison.OrdinalIgnoreCase) || fc.Contains("ComboBox") || fc.Contains("Search")) { why = "focus in casella di testo: " + fc; return false; } // rinomina, barra indirizzi
        }
        if (!IsClipboardFormatAvailable(CF_HDROP)) { why = "negli appunti non ci sono file"; return false; }
        // Taglia+incolla sempre intercettato; la copia (Ctrl+C → Ctrl+V) solo se InterceptCopy (predefinito: sì).
        if (!InterceptCopy && !ClipboardIsCut()) { why = "copia (Ctrl+C): gestita da Windows"; return false; }
        return true;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterClipboardFormat(string n);
    [DllImport("user32.dll")] static extern bool OpenClipboard(IntPtr h);
    [DllImport("user32.dll")] static extern bool CloseClipboard();
    [DllImport("user32.dll")] static extern IntPtr GetClipboardData(uint f);
    [DllImport("kernel32.dll")] static extern IntPtr GlobalLock(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool GlobalUnlock(IntPtr h);
    static readonly uint CfDropEffect = RegisterClipboardFormat("Preferred DropEffect");

    /// <summary>true se gli appunti contengono file TAGLIATI ("Preferred DropEffect" = MOVE, senza COPY). Lettura veloce; in dubbio false.</summary>
    static bool ClipboardIsCut()
    {
        if (!IsClipboardFormatAvailable(CfDropEffect)) return false;
        if (!OpenClipboard(IntPtr.Zero)) return false;
        try
        {
            var h = GetClipboardData(CfDropEffect); if (h == IntPtr.Zero) return false;
            var p = GlobalLock(h); if (p == IntPtr.Zero) return false;
            try { int v = Marshal.ReadInt32(p); return (v & 2) != 0 && (v & 1) == 0; }
            finally { GlobalUnlock(h); }
        }
        catch { return false; }
        finally { CloseClipboard(); }
    }

    /// <summary>Rimanda a Esplora un Ctrl+V "vero" (contrassegnato, quindi ignorato dal nostro hook).</summary>
    public static void PassThroughPaste()
    {
        INPUT Mk(ushort vk, uint fl) => new() { type = 1, ki = new KI { vk = vk, flags = fl, extra = Marker } };
        var inp = new[] { Mk(VK_V, 0), Mk(VK_V, 2) };   // Ctrl è ancora premuto dall'utente
        SendInput((uint)inp.Length, inp, Marshal.SizeOf<INPUT>());
    }

    public void Dispose() { if (_h != IntPtr.Zero) UnhookWindowsHookEx(_h); _h = IntPtr.Zero; }
}

/// <summary>Trova la cartella aperta nella finestra di Esplora in primo piano (Shell.Application).</summary>
static class ShellFolders
{
    public static string? ForWindow(IntPtr hwnd)
    {
        var sb = new StringBuilder(64);
        GetClassNameW(hwnd, sb, 64);
        if (sb.ToString() is "Progman" or "WorkerW") return Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        var t = Type.GetTypeFromProgID("Shell.Application");
        if (t == null) return null;
        dynamic? app = Activator.CreateInstance(t);
        if (app == null) return null;
        var matches = new List<string>();
        foreach (dynamic w in app.Windows())
        {
            try
            {
                if ((long)w.HWND != hwnd.ToInt64()) continue;
                string? p = w.Document?.Folder?.Self?.Path;
                if (p != null) matches.Add(p);
            }
            catch { }
        }
        Log.Write($"ShellFolders: {matches.Count} cartelle per la finestra {hwnd}: " + string.Join(" | ", matches));
        // Windows 11 con schede: più cartelle per lo stesso HWND -> scegli la scheda attiva (focus / UIA)
        if (matches.Count > 1) { var act = ActiveTab(app, hwnd); if (act != null) matches = new List<string> { act }; }
        if (matches.Count != 1) return null;
        var path = matches[0];
        return Directory.Exists(path) ? path : null;   // scarta cartelle virtuali (Questo PC, Cestino, zip...)
    }
    /// <summary>Win11: ogni scheda ha una finestra figlia "ShellTabWindowClass". La scheda attiva è quella
    /// che contiene il focus della tastiera (è lì che arriva il Ctrl+V). IsWindowVisible e il cloak DWM NON
    /// bastano: su Win11 tutte le schede risultano visibili e non cloaked. Fallback: scheda selezionata via UIA.</summary>
    static string? ActiveTab(dynamic app, IntPtr top)
    {
        try
        {
            var active = TabFromFocus(top);
            if (active != IntPtr.Zero)
            {
                foreach (dynamic w in app.Windows())
                {
                    try
                    {
                        if ((long)w.HWND != top.ToInt64()) continue;
                        var sp = (IServiceProvider2)w;
                        var sidTop = new Guid("4C96BE40-915C-11CF-99D3-00AA004AE837");   // SID_STopLevelBrowser
                        var iidSb = new Guid("000214E2-0000-0000-C000-000000000046");     // IShellBrowser
                        sp.QueryService(ref sidTop, ref iidSb, out var sbObj);
                        var sb = (IShellBrowserWnd)sbObj;
                        sb.GetWindow(out var tabWnd);
                        if (tabWnd == active)
                        {
                            string? p = w.Document?.Folder?.Self?.Path;
                            if (p != null) { Log.Write("ShellFolders: scheda attiva via focus"); return p; }
                        }
                    }
                    catch { }
                }
            }
            // fallback: nome della scheda selezionata (UI Automation) -> confronto col nome della cartella
            var selName = SelectedTabName(top);
            if (selName != null)
            {
                var byName = new List<string>();
                foreach (dynamic w in app.Windows())
                {
                    try
                    {
                        if ((long)w.HWND != top.ToInt64()) continue;
                        string? p = w.Document?.Folder?.Self?.Path;
                        if (p != null && string.Equals(Path.GetFileName(p.TrimEnd('\\')), selName, StringComparison.OrdinalIgnoreCase)) byName.Add(p);
                    }
                    catch { }
                }
                Log.Write($"ShellFolders: scheda selezionata UIA '{selName}', corrispondenze = {byName.Count}");
                if (byName.Count == 1) return byName[0];   // ambigua (due schede con lo stesso nome): passa a Esplora
            }
            Log.Write("ShellFolders: scheda attiva non identificata");
            return null;
        }
        catch { return null; }
    }

    /// <summary>Risale la catena dei parent dal focus della tastiera fino alla finestra della scheda (ShellTabWindowClass).</summary>
    static IntPtr TabFromFocus(IntPtr top)
    {
        var tid = GetWindowThreadProcessId(top, out _);
        var gi = new GUITHREADINFO { cbSize = Marshal.SizeOf<GUITHREADINFO>() };
        if (!GetGUIThreadInfo(tid, ref gi) || gi.focus == IntPtr.Zero) return IntPtr.Zero;
        var h = gi.focus; var sb = new StringBuilder(64);
        while (h != IntPtr.Zero)
        {
            sb.Clear(); GetClassNameW(h, sb, 64);
            if (sb.ToString() == "ShellTabWindowClass") return h;
            h = GetParent(h);
        }
        return IntPtr.Zero;
    }

    /// <summary>Nome della scheda selezionata nella barra delle schede di Esplora (UI Automation).</summary>
    static string? SelectedTabName(IntPtr top)
    {
        try
        {
            var root = System.Windows.Automation.AutomationElement.FromHandle(top);
            if (root == null) return null;
            var tabCond = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.Tab);
            var tab = root.FindFirst(System.Windows.Automation.TreeScope.Descendants, tabCond);
            if (tab == null) return null;
            var itemCond = new System.Windows.Automation.PropertyCondition(System.Windows.Automation.AutomationElement.ControlTypeProperty, System.Windows.Automation.ControlType.TabItem);
            foreach (System.Windows.Automation.AutomationElement it in tab.FindAll(System.Windows.Automation.TreeScope.Descendants, itemCond))
            {
                try
                {
                    if (it.TryGetCurrentPattern(System.Windows.Automation.SelectionItemPattern.Pattern, out var p)
                        && ((System.Windows.Automation.SelectionItemPattern)p).Current.IsSelected)
                    {
                        var n = it.Current.Name;
                        if (!string.IsNullOrEmpty(n)) return n;
                    }
                }
                catch { }
            }
            return null;
        }
        catch { return null; }
    }

    [StructLayout(LayoutKind.Sequential)] struct GUITHREADINFO { public int cbSize, flags; public IntPtr active, focus, capture, menuOwner, moveSize, caret; public int l, t, r, b; }
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern bool GetGUIThreadInfo(uint tid, ref GUITHREADINFO i);
    [System.Runtime.InteropServices.DllImport("user32.dll")] static extern IntPtr GetParent(IntPtr h);
    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("6D5140C1-7436-11CE-8034-00AA006009FA"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    interface IServiceProvider2 { void QueryService(ref Guid guidService, ref Guid riid, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.Interface)] out object ppv); }
    [System.Runtime.InteropServices.ComImport, System.Runtime.InteropServices.Guid("000214E2-0000-0000-C000-000000000046"), System.Runtime.InteropServices.InterfaceType(System.Runtime.InteropServices.ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellBrowserWnd { void GetWindow(out IntPtr phwnd); }
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetClassNameW(IntPtr h, StringBuilder s, int n);
}
