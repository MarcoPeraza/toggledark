// toggledark - sits in the tray and flips Windows between light and dark mode on Ctrl+Alt+D.
//
// A file-based .NET 11 app, so there is no project file:
//   dotnet run toggledark.cs             run from source
//   dotnet publish toggledark.cs -o .    build toggledark.exe

#:property TargetFramework=net11.0-windows
#:property OutputType=WinExe
#:property UseWindowsForms=true
#:property ApplicationHighDpiMode=PerMonitorV2
#:property PublishAot=false
#:property PublishSingleFile=true
#:property SelfContained=true
#:property PublishTrimmed=true
#:property _SuppressWinFormsTrimError=true
#:property BuiltInComInteropSupport=true
#:property EnableCompressionInSingleFile=true
#:property DebugType=none

using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;
using Microsoft.Win32;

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
    const string PersonalizeKey = @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    const uint MOD_ALT = 0x1, MOD_CONTROL = 0x2, MOD_SHIFT = 0x4, MOD_WIN = 0x8, MOD_NOREPEAT = 0x4000;
    const int WM_SETTINGCHANGE = 0x1A, WM_HOTKEY = 0x312;
    const uint SMTO_ABORTIFHUNG = 0x2;
    const nint HWND_BROADCAST = 0xffff;

    [DllImport("user32")]
    static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, Keys key);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern nint SendMessageTimeout(nint hWnd, int msg, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);

    // Tray icon: a half-filled circle, in whichever color contrasts with the taskbar.
    static readonly Icon BlackIcon = DrawIcon(Color.Black), WhiteIcon = DrawIcon(Color.White);

    readonly NotifyIcon tray = new() { Text = $"{AppName} ({HotkeyName})" };

    [STAThread]
    static void Main()
    {
        using Mutex mutex = new(true, AppName, out bool firstInstance);
        if (firstInstance) new ToggleDark().Run();
    }

    void Run()
    {
        ApplicationConfiguration.Initialize();

        // A plain hidden top-level window: receives WM_HOTKEY and the WM_SETTINGCHANGE broadcasts.
        CreateHandle(new());

        if (!RegisterHotKey(Handle, 1, HotkeyModifiers | MOD_NOREPEAT, HotkeyKey))
        {
            MessageBox.Show($"{HotkeyName} is already in use by another program.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
            return;
        }

        ToolStripMenuItem startup = new("Run at startup", null, (_, _) => RunAtStartup = !RunAtStartup);
        tray.ContextMenuStrip = new()
        {
            Items =
            {
                { $"Toggle dark mode ({HotkeyName})", null, (_, _) => ToggleAndReport() },
                startup,
                "-",
                { "Exit", null, (_, _) => Application.ExitThread() },
            },
        };
        tray.ContextMenuStrip.Opening += (_, _) => startup.Checked = RunAtStartup;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleAndReport(); };
        UpdateIcon();
        tray.Visible = true;

        Application.Run();
        tray.Dispose();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) ToggleAndReport();
        else if (m.Msg == WM_SETTINGCHANGE) UpdateIcon();   // also catches changes made in Settings
        base.WndProc(ref m);
    }

    void UpdateIcon() => tray.Icon = IsLight("SystemUsesLightTheme") ? BlackIcon : WhiteIcon;

    void ToggleAndReport()
    {
        try { Toggle(); }
        catch (Exception e) { tray.ShowBalloonTip(5000, AppName, e.Message, ToolTipIcon.Error); }
    }

    static void Toggle()
    {
        bool wasLight = IsLight("AppsUseLightTheme"), light = !wasLight;
        SetLight("SystemUsesLightTheme", light);
        SetLight("AppsUseLightTheme", light);

        try { SetWallpaper(light ? LightWallpaper : DarkWallpaper); }
        finally   // finish the theme switch even if the wallpaper couldn't be set
        {
            // Required to make the taskbar pick up the new setting
            SendMessageTimeout(HWND_BROADCAST, WM_SETTINGCHANGE, 0, "ImmersiveColorSet", SMTO_ABORTIFHUNG, 1000, out _);

            // hack to make taskbars on all monitors pick up the change. Otherwise they get out of sync.
            // it works, even though it seems like it shouldn't.
            SetLight("SystemUsesLightTheme", wasLight);
            SetLight("SystemUsesLightTheme", light);
        }
    }

    static bool IsLight(string setting) => Registry.GetValue(PersonalizeKey, setting, null) is not 0;

    static void SetLight(string setting, bool light) => Registry.SetValue(PersonalizeKey, setting, light ? 1 : 0);

    static void SetWallpaper(string pattern)
    {
        var pictures = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures");
        if (Directory.EnumerateFiles(pictures, pattern).Order().FirstOrDefault() is not { } file) return;

        var wallpaper = (IDesktopWallpaper)Activator.CreateInstance(Type.GetTypeFromCLSID(new("C2CF3110-460E-4fc1-B9D0-8A1C0C9CC4BD"))!)!;
        wallpaper.SetWallpaper(null, file);
        Marshal.ReleaseComObject(wallpaper);
    }

    static Icon DrawIcon(Color color)
    {
        using Bitmap bitmap = new(32, 32);
        using var g = Graphics.FromImage(bitmap);
        using Pen pen = new(color, 3);
        using SolidBrush brush = new(color);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.DrawEllipse(pen, 3, 3, 26, 26);
        g.FillPie(brush, 3, 3, 26, 26, 90, 180);
        return Icon.FromHandle(bitmap.GetHicon());   // never freed: only two are ever made, and they live as long as the app
    }

    static string StartupCommand => $"\"{Environment.ProcessPath}\"";

    static bool RunAtStartup
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            return StartupCommand.Equals(run?.GetValue(AppName) as string, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) run.SetValue(AppName, StartupCommand);
            else run.DeleteValue(AppName, false);
        }
    }
}

[ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDesktopWallpaper
{
    void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
}
