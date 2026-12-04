// toggledark - sits in the tray and flips Windows between light and dark mode on Ctrl+Alt+D.
//
// Build with the C# compiler that ships with Windows (no SDK or project file needed):
//   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /optimize /target:winexe toggledark.cs
//
// That compiler only understands C# 5, so newer syntax (string interpolation, ?., out var) won't compile.

using System;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

[ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDesktopWallpaper
{
    void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
}

sealed class ToggleDark : NativeWindow
{
    // ---- Settings --------------------------------------------------------------------------
    const uint HotkeyModifiers = MOD_CONTROL | MOD_ALT;
    const Keys HotkeyKey = Keys.D;
    const string HotkeyName = "Ctrl+Alt+D";

    // Wallpapers are the first files matching these patterns in %USERPROFILE%\Pictures.
    // If nothing matches, the wallpaper is left alone.
    const string LightWallpaper = "lightwallpaper*";
    const string DarkWallpaper = "darkwallpaper*";
    // ----------------------------------------------------------------------------------------

    const string AppName = "toggledark";
    const string PersonalizeKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    const int WM_SETTINGCHANGE = 0x1A, WM_HOTKEY = 0x312;
    const uint SMTO_ABORTIFHUNG = 0x2;
    const int HotkeyId = 1;
    static readonly IntPtr HWND_BROADCAST = new IntPtr(0xffff);

    [DllImport("user32.dll", SetLastError = true)]
    static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll")]
    static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr SendMessageTimeout(IntPtr hWnd, uint msg, UIntPtr wParam, string lParam,
                                            uint fuFlags, uint uTimeout, out UIntPtr lpdwResult);

    [DllImport("user32.dll")]
    static extern bool DestroyIcon(IntPtr hIcon);

    readonly NotifyIcon tray = new NotifyIcon();
    bool iconIsLight;

    [STAThread]
    static void Main()
    {
        bool firstInstance;
        using (new Mutex(true, AppName + "-single-instance", out firstInstance))
        {
            if (!firstInstance) return;
            ToggleDark app = new ToggleDark();
            if (app.Start()) Application.Run();
        }
    }

    bool Start()
    {
        // A plain hidden top-level window: receives WM_HOTKEY and the WM_SETTINGCHANGE broadcasts.
        CreateHandle(new CreateParams());

        if (!RegisterHotKey(Handle, HotkeyId, HotkeyModifiers | MOD_NOREPEAT, (uint)HotkeyKey))
        {
            MessageBox.Show(HotkeyName + " is already in use by another program.", AppName,
                            MessageBoxButtons.OK, MessageBoxIcon.Error);
            return false;
        }

        MenuItem startup = new MenuItem("Run at startup", delegate { RunAtStartup = !RunAtStartup; });
        ContextMenu menu = new ContextMenu(new MenuItem[] {
            new MenuItem("Toggle dark mode\t" + HotkeyName, delegate { ToggleAndReport(); }),
            startup,
            new MenuItem("-"),
            new MenuItem("Exit", delegate { Exit(); }),
        });
        menu.Popup += delegate { startup.Checked = RunAtStartup; };

        tray.ContextMenu = menu;
        tray.Text = AppName + " (" + HotkeyName + ")";
        tray.MouseClick += delegate(object sender, MouseEventArgs e) { if (e.Button == MouseButtons.Left) ToggleAndReport(); };
        UpdateIcon();
        tray.Visible = true;
        return true;
    }

    void Exit()
    {
        UnregisterHotKey(Handle, HotkeyId);
        tray.Visible = false;
        Application.ExitThread();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY && (int)m.WParam == HotkeyId) ToggleAndReport();
        else if (m.Msg == WM_SETTINGCHANGE) UpdateIcon();   // also catches changes made in Settings
        base.WndProc(ref m);
    }

    void ToggleAndReport()
    {
        try { Toggle(); }
        catch (Exception e) { tray.ShowBalloonTip(5000, AppName, e.Message, ToolTipIcon.Error); }
    }

    static void Toggle()
    {
        using (RegistryKey key = Registry.CurrentUser.OpenSubKey(PersonalizeKey, true))
        {
            int old = (int)key.GetValue("AppsUseLightTheme", 1);
            int now = old == 0 ? 1 : 0;
            key.SetValue("SystemUsesLightTheme", now, RegistryValueKind.DWord);
            key.SetValue("AppsUseLightTheme", now, RegistryValueKind.DWord);

            Exception wallpaperError = null;
            try { SetWallpaper(now == 1 ? LightWallpaper : DarkWallpaper); }
            catch (Exception e) { wallpaperError = e; }   // still finish the theme switch below

            // Required to make the taskbar pick up the new setting
            UIntPtr result;
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, UIntPtr.Zero, "ImmersiveColorSet",
                               SMTO_ABORTIFHUNG, 1000, out result);

            // hack to make taskbars on all monitors pick up the change. Otherwise they get out of sync.
            // it works, even though it seems like it shouldn't.
            key.SetValue("SystemUsesLightTheme", old, RegistryValueKind.DWord);
            key.SetValue("SystemUsesLightTheme", now, RegistryValueKind.DWord);

            if (wallpaperError != null) throw new Exception("Could not set wallpaper: " + wallpaperError.Message);
        }
    }

    static void SetWallpaper(string pattern)
    {
        string pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
        string[] matches = Directory.GetFiles(pictures, pattern);
        if (matches.Length == 0) return;
        Array.Sort(matches, StringComparer.OrdinalIgnoreCase);

        IDesktopWallpaper wallpaper = (IDesktopWallpaper)Activator.CreateInstance(
            Type.GetTypeFromCLSID(new Guid("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD")));
        try { wallpaper.SetWallpaper(null, matches[0]); }
        finally { Marshal.ReleaseComObject(wallpaper); }
    }

    // Tray icon: a half-filled circle, drawn in whichever color contrasts with the taskbar.
    void UpdateIcon()
    {
        bool light = (int)Registry.GetValue(@"HKEY_CURRENT_USER\" + PersonalizeKey, "SystemUsesLightTheme", 1) != 0;
        Icon old = tray.Icon;
        if (old != null && light == iconIsLight) return;

        tray.Icon = DrawIcon(light ? Color.Black : Color.White);
        iconIsLight = light;
        if (old != null) old.Dispose();
    }

    static Icon DrawIcon(Color color)
    {
        using (Bitmap bitmap = new Bitmap(32, 32))
        {
            using (Graphics g = Graphics.FromImage(bitmap))
            using (Pen pen = new Pen(color, 3))
            using (Brush brush = new SolidBrush(color))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.DrawEllipse(pen, 3, 3, 26, 26);
                g.FillPie(brush, 3, 3, 26, 26, 90, 180);
            }
            IntPtr handle = bitmap.GetHicon();
            try
            {
                // Clone so the returned Icon owns its own handle and we can free this one.
                using (Icon borrowed = Icon.FromHandle(handle)) return (Icon)borrowed.Clone();
            }
            finally { DestroyIcon(handle); }
        }
    }

    static bool RunAtStartup
    {
        get
        {
            string command = Registry.GetValue(@"HKEY_CURRENT_USER\" + RunKey, AppName, null) as string;
            return string.Equals(command, StartupCommand, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
            {
                if (value) key.SetValue(AppName, StartupCommand);
                else key.DeleteValue(AppName, false);
            }
        }
    }

    static string StartupCommand
    {
        get { return "\"" + Application.ExecutablePath + "\""; }
    }
}
