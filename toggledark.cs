// toggledark - sits in the tray and flips Windows between light and dark mode on a hotkey (Ctrl+Alt+D unless changed).
// The hotkey and each mode's wallpaper are set in the tray menu's Settings dialog or in the registry: see Settings below.
//
// A .NET 11 app:
//   dotnet run     run from source
//   ./build.ps1    build toggledark.exe, and the MSIX packages of it that toggledark.csproj describes

#pragma warning disable CA1416 // annoying warning that certain functions are only available on Windows.

using System.Drawing.Drawing2D;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using Windows.ApplicationModel;

sealed class ToggleDark : NativeWindow
{
    internal const string AppName = "toggledark";
    const string PersonalizeKey = @"HKEY_CURRENT_USER\SOFTWARE\Microsoft\Windows\CurrentVersion\Themes\Personalize";
    const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

    const int WM_SETTINGCHANGE = 0x1A, WM_HOTKEY = 0x312, WM_APP = 0x8000;
    const uint SMTO_ABORTIFHUNG = 0x2;
    const nint HWND_BROADCAST = 0xffff;
    const uint REG_NOTIFY_CHANGE_LAST_SET = 0x4;
    const int APPMODEL_ERROR_NO_PACKAGE = 15700;

    [DllImport("kernel32")]
    static extern int GetCurrentPackageFullName(ref int length, nint fullName);

    [DllImport("user32", CharSet = CharSet.Unicode)]
    static extern nint SendMessageTimeout(nint hWnd, int msg, nuint wParam, string lParam, uint flags, uint timeout, out nuint result);

    [DllImport("user32")]
    static extern bool PostMessage(nint hWnd, int msg, nint wParam, nint lParam);

    [DllImport("advapi32")]
    static extern int RegNotifyChangeKeyValue(SafeRegistryHandle key, bool watchSubtree, uint filter, SafeWaitHandle @event, bool asynchronous);

    // Tray icon: a half-filled circle, in whichever color contrasts with the taskbar.
    static readonly Icon BlackIcon = DrawIcon(Color.Black), WhiteIcon = DrawIcon(Color.White);

    readonly NotifyIcon tray = new();
    readonly ToolStripMenuItem toggleItem = new("Toggle dark mode");

    readonly AutoResetEvent settingsChanged = new(false);
    RegistryKey settingsKey = Settings.OpenKey();
    string? appliedHotkey;   // the Hotkey setting as of the last ApplyHotkey
    SettingsDialog? dialog;

    [STAThread]
    static void Main()
    {
        using Mutex mutex = new(true, AppName, out bool firstInstance);
        if (!firstInstance) return;

        // This makes the process DPI-aware, and it has to come before any window object is constructed, this one and the
        // tray icon's included: a NativeWindow keeps for good the DPI awareness that was in force when it was constructed,
        // not when its handle is created. An unaware tray icon opens its menu at scaled-down cursor coordinates, which
        // on a 200% screen is the middle of it.
        ApplicationConfiguration.Initialize();
        new ToggleDark().Run();
    }

    void Run()
    {
        UpdateColorMode();

        // A plain hidden top-level window: receives WM_HOTKEY and the WM_SETTINGCHANGE broadcasts.
        CreateHandle(new());

        ToolStripMenuItem startup = new("Run at startup", null, (_, _) => Report(() => RunAtStartup = !RunAtStartup));
        toggleItem.Click += (_, _) => ToggleAndReport();
        tray.ContextMenuStrip = new()
        {
            Items =
            {
                toggleItem,
                startup,
                { "Settings…", null, (_, _) => ShowSettings() },
                "-",
                { "Exit", null, (_, _) => Application.ExitThread() },
            },
        };
        tray.ContextMenuStrip.Opening += (_, _) => startup.Checked = RunAtStartup;
        tray.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ToggleAndReport(); };
        UpdateIcon();
        tray.Visible = true;

        // Settings edited in the registry take effect right away: the wait hands each change to WndProc as a WM_APP.
        nint window = Handle;
        ThreadPool.RegisterWaitForSingleObject(settingsChanged, (_, _) => PostMessage(window, WM_APP, 0, 0), null, -1, false);
        WatchSettings();
        ApplyHotkey();

        Application.Run();
        tray.Dispose();
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_HOTKEY) ToggleAndReport();
        else if (m.Msg == WM_SETTINGCHANGE)   // also catches changes made in Settings
        {
            UpdateIcon();
            UpdateColorMode();
        }
        else if (m.Msg == WM_APP)
        {
            WatchSettings();
            if (dialog == null) ApplyHotkey();   // the wallpapers need no applying: they're read at each toggle
        }
        base.WndProc(ref m);
    }

    // Asks for settingsChanged to be signaled at the next change to the settings. Each request is good for one change.
    void WatchSettings()
    {
        if (Watch() == 0) return;
        settingsKey.Dispose();   // someone deleted the key: watch its replacement
        settingsKey = Settings.OpenKey();
        Watch();

        int Watch() => RegNotifyChangeKeyValue(settingsKey.Handle, false, REG_NOTIFY_CHANGE_LAST_SET, settingsChanged.SafeWaitHandle, true);
    }

    void ApplyHotkey()
    {
        var setting = Settings.Hotkey;
        if (setting == appliedHotkey) return;
        appliedHotkey = setting;

        var error = Hotkey.Register(Handle, setting, out var hotkey);
        var name = error == null && !hotkey.IsNone ? hotkey.ToString() : null;
        tray.Text = name == null ? AppName : $"{AppName} ({name})";
        toggleItem.ShortcutKeyDisplayString = name;
        if (error != null) tray.ShowBalloonTip(5000, AppName, error, ToolTipIcon.Error);
    }

    void ShowSettings()
    {
        if (dialog != null) { dialog.Activate(); return; }

        Hotkey.Unregister(Handle);   // so that the current hotkey can be typed into the dialog
        appliedHotkey = null;
        using (dialog = new()) dialog.ShowDialog();
        dialog = null;
        ApplyHotkey();
        UpdateColorMode();
    }

    void UpdateIcon() => tray.Icon = IsLight("SystemUsesLightTheme") ? BlackIcon : WhiteIcon;

    // Makes the menu and the dialog light or dark, as the system has apps be. WinForms doesn't keep up with the system by
    // itself, and a window gets its look for good when it's created, so an open dialog is left as it is until it's closed.
    void UpdateColorMode()
    {
        if (dialog == null) Application.SetColorMode(Application.SystemColorMode);
    }

    void ToggleAndReport() => Report(Toggle);

    // Does the action, and says so in a balloon if it fails.
    void Report(Action action)
    {
        try { action(); }
        catch (Exception e) { tray.ShowBalloonTip(5000, AppName, e.Message, ToolTipIcon.Error); }
    }

    static void Toggle()
    {
        bool wasLight = IsLight("AppsUseLightTheme"), light = !wasLight;
        SetLight("SystemUsesLightTheme", light);
        SetLight("AppsUseLightTheme", light);

        try { SetWallpaper(light ? Settings.LightWallpaper : Settings.DarkWallpaper); }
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

    // The full path that a wallpaper setting stands for, wildcards and all.
    internal static string WallpaperPath(string setting) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Pictures", setting);

    static void SetWallpaper(string setting)
    {
        if (setting == "") return;

        var path = WallpaperPath(setting);
        var name = Path.GetFileName(path);
        if (Directory.EnumerateFiles(Path.GetDirectoryName(path)!, name).Order().FirstOrDefault() is not { } file)
        {
            if (name.AsSpan().ContainsAny('*', '?')) return;
            throw new FileNotFoundException($"Wallpaper not found: {path}");
        }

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

    // Whether the app is running from its MSIX package, as installed from the Store, and not as a plain exe.
    static readonly bool Packaged = IsPackaged();

    static bool IsPackaged()
    {
        int length = 0;
        return GetCurrentPackageFullName(ref length, 0) != APPMODEL_ERROR_NO_PACKAGE;
    }

    // A plain exe starts with Windows by an entry under the Run key. A package can't use one, as its folder changes with
    // every update: it has the startup task that Package.appxmanifest declares, which also puts it in Settings > Apps > Startup.
    static bool RunAtStartup
    {
        get
        {
            if (Packaged) return IsEnabled(GetStartupTask().State);

            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            return StartupCommand.Equals(run?.GetValue(AppName) as string, StringComparison.OrdinalIgnoreCase);
        }
        set
        {
            if (Packaged)
            {
                var task = GetStartupTask();
                if (!value) task.Disable();
                else if (!IsEnabled(task.RequestEnableAsync().AsTask().GetAwaiter().GetResult()))
                {
                    // Once the user has turned the task off in Settings or Task Manager, only they can turn it back on.
                    throw new InvalidOperationException($"Windows has {AppName} turned off under Settings > Apps > Startup. Turn it on there.");
                }
                return;
            }

            using var run = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) run.SetValue(AppName, StartupCommand);
            else run.DeleteValue(AppName, false);
        }
    }

    static StartupTask GetStartupTask() => StartupTask.GetAsync(AppName).AsTask().GetAwaiter().GetResult();

    static bool IsEnabled(StartupTaskState state) => state is StartupTaskState.Enabled or StartupTaskState.EnabledByPolicy;
}

// The settings are string values under HKCU\Software\toggledark, named as the properties here. They can be edited there
// or in the Settings dialog, and take effect immediately either way.
static class Settings
{
    static readonly Dictionary<string, string> Defaults = new()
    {
        ["Hotkey"] = "Ctrl+Alt+D",
        ["LightWallpaper"] = Environment.GetEnvironmentVariable("SystemRoot") + """\Web\Wallpaper\Windows\img0.jpg""",
        ["DarkWallpaper"] = Environment.GetEnvironmentVariable("SystemRoot") + """\Web\Wallpaper\Windows\img19.jpg""",
    };

    // See Hotkey for the format.
    public static string Hotkey { get => Get(); set => Set(value); }

    // The picture to switch the wallpaper to along with each mode. A relative path is relative to %USERPROFILE%\Pictures,
    // and the file name may have wildcards, for the first file that matches. The wallpaper is left alone if the setting
    // is empty or its wildcards match nothing.
    public static string LightWallpaper { get => Get(); set => Set(value); }
    public static string DarkWallpaper { get => Get(); set => Set(value); }

    // Any setting that's missing is first written with its default, so that they're all there to be found in regedit.
    public static RegistryKey OpenKey()
    {
        var key = Registry.CurrentUser.CreateSubKey($@"Software\{ToggleDark.AppName}");
        foreach (var (name, value) in Defaults)
            if (key.GetValue(name) is not string) key.SetValue(name, value);
        return key;
    }

    static string Get([CallerMemberName] string name = "")
    {
        using var key = OpenKey();
        return (string)key.GetValue(name)!;
    }

    static void Set(string value, [CallerMemberName] string name = "")
    {
        using var key = OpenKey();
        key.SetValue(name, value);
    }
}

// A global hotkey. As text it's like "Ctrl+Alt+D": any of Ctrl, Alt, Shift and Win, then a key, which is a digit or a name
// from System.Windows.Forms.Keys such as F12, Space or Oemtilde. Empty text is no hotkey.
readonly record struct Hotkey(uint Modifiers, Keys Key)
{
    public const uint Alt = 0x1, Ctrl = 0x2, Shift = 0x4, Win = 0x8;   // the MOD_ values of RegisterHotKey
    const uint MOD_NOREPEAT = 0x4000;
    const int Id = 1;

    static readonly (uint Modifier, string Name)[] ModifierNames = [(Ctrl, "Ctrl"), (Alt, "Alt"), (Shift, "Shift"), (Win, "Win")];

    [DllImport("user32")]
    static extern bool RegisterHotKey(nint hWnd, int id, uint modifiers, Keys key);

    [DllImport("user32")]
    static extern bool UnregisterHotKey(nint hWnd, int id);

    public bool IsNone => Key == Keys.None;

    public static bool TryParse(string text, out Hotkey hotkey)
    {
        hotkey = default;
        if (string.IsNullOrWhiteSpace(text)) return true;

        var parts = text.Split('+', StringSplitOptions.TrimEntries);
        uint modifiers = 0;
        foreach (var part in parts[..^1])
        {
            var modifier = ModifierNames.FirstOrDefault(m => m.Name.Equals(part, StringComparison.OrdinalIgnoreCase)).Modifier;
            if (modifier == 0) return false;
            modifiers |= modifier;
        }

        var name = parts[^1];
        if (name is [>= '0' and <= '9']) name = "D" + name;   // the digits are Keys.D0 to D9
        if (!Enum.TryParse(name, true, out Keys key) || key == Keys.None || (key & ~Keys.KeyCode) != 0) return false;

        hotkey = new(modifiers, key);
        return true;
    }

    // Makes the hotkey that text describes the window's hotkey, in place of any it had.
    // Returns what went wrong, or null if nothing did.
    public static string? Register(nint window, string text, out Hotkey hotkey)
    {
        Unregister(window);
        if (!TryParse(text, out hotkey)) return $"\"{text}\" is not a valid hotkey.";
        if (!hotkey.IsNone && !RegisterHotKey(window, Id, hotkey.Modifiers | MOD_NOREPEAT, hotkey.Key))
            return $"{hotkey} is already in use by another program.";
        return null;
    }

    public static void Unregister(nint window) => UnregisterHotKey(window, Id);

    public override string ToString()
    {
        if (IsNone) return "";

        var text = "";
        foreach (var (modifier, name) in ModifierNames)
            if ((Modifiers & modifier) != 0) text += name + "+";
        return text + (Key is >= Keys.D0 and <= Keys.D9 ? ((char)Key).ToString() : Key.ToString());
    }
}

sealed class SettingsDialog : Form
{
    [DllImport("user32")]
    static extern short GetKeyState(Keys key);

    readonly TextBox hotkeyBox = new() { Text = Settings.Hotkey, Width = 160, ReadOnly = true, BackColor = SystemColors.Window };
    readonly TextBox lightBox = WallpaperBox(Settings.LightWallpaper), darkBox = WallpaperBox(Settings.DarkWallpaper);

    public SettingsDialog()
    {
        SuspendLayout();
        AutoScaleDimensions = new(96, 96);
        AutoScaleMode = AutoScaleMode.Dpi;
        Text = $"{ToggleDark.AppName} settings";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = MinimizeBox = ShowIcon = false;
        StartPosition = FormStartPosition.CenterScreen;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;

        hotkeyBox.KeyDown += HotkeyBoxKeyDown;

        Button ok = new() { Text = "OK", AutoSize = true };
        Button cancel = new() { Text = "Cancel", AutoSize = true, DialogResult = DialogResult.Cancel };
        ok.Click += (_, _) => Save();
        AcceptButton = ok;
        CancelButton = cancel;
        FlowLayoutPanel buttons = new() { AutoSize = true, Anchor = AnchorStyles.Right, Controls = { ok, cancel } };

        TableLayoutPanel table = new() { AutoSize = true, ColumnCount = 3, Padding = new(8) };
        table.Controls.Add(Caption("Hotkey:"), 0, 0);
        table.Controls.Add(hotkeyBox, 1, 0);
        table.Controls.Add(Hint("Press the new hotkey in the box, or Backspace for none."), 1, 1);
        table.Controls.Add(Caption("Light wallpaper:"), 0, 2);
        table.Controls.Add(lightBox, 1, 2);
        table.Controls.Add(BrowseButton(lightBox), 2, 2);
        table.Controls.Add(Caption("Dark wallpaper:"), 0, 3);
        table.Controls.Add(darkBox, 1, 3);
        table.Controls.Add(BrowseButton(darkBox), 2, 3);
        table.Controls.Add(Hint("A name without a folder is looked for in Pictures, and can use * as a wildcard. "
            + "Leave empty to keep the wallpaper as it is."), 1, 4);
        table.Controls.Add(buttons, 0, 5);
        table.SetColumnSpan(buttons, 3);
        Controls.Add(table);

        ResumeLayout(false);
        PerformLayout();
    }

    static TextBox WallpaperBox(string text) => new() { Text = text, Width = 340, Anchor = AnchorStyles.Left | AnchorStyles.Right };

    static Label Caption(string text) => new() { Text = text, AutoSize = true, Anchor = AnchorStyles.Left };

    static Label Hint(string text) =>
        new() { Text = text, AutoSize = true, MaximumSize = new(340, 0), ForeColor = SystemColors.GrayText, Margin = new(3, 0, 3, 10) };

    Button BrowseButton(TextBox box)
    {
        Button button = new() { Text = "Browse…", AutoSize = true };
        button.Click += (_, _) =>
        {
            using OpenFileDialog open = new()
            {
                Filter = "Pictures|*.jpg;*.jpeg;*.png;*.bmp;*.gif;*.tif;*.tiff;*.webp;*.heic|All files|*.*",
                InitialDirectory = Path.GetDirectoryName(ToggleDark.WallpaperPath(Clean(box.Text))),
            };
            if (open.ShowDialog(this) == DialogResult.OK) box.Text = open.FileName;
        };
        return button;
    }

    // Typing in the hotkey box sets it to whatever combination was pressed.
    void HotkeyBoxKeyDown(object? sender, KeyEventArgs e)
    {
        e.SuppressKeyPress = true;
        if (e.KeyCode is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin) return;   // the key is yet to come

        bool win = GetKeyState(Keys.LWin) < 0 || GetKeyState(Keys.RWin) < 0;
        uint modifiers = (e.Control ? Hotkey.Ctrl : 0) | (e.Alt ? Hotkey.Alt : 0) | (e.Shift ? Hotkey.Shift : 0) | (win ? Hotkey.Win : 0);

        // A key on its own is no good as a global hotkey, the function keys excepted.
        if (modifiers != 0 || e.KeyCode is >= Keys.F1 and <= Keys.F24) hotkeyBox.Text = new Hotkey(modifiers, e.KeyCode).ToString();
        else if (e.KeyCode is Keys.Back or Keys.Delete) hotkeyBox.Text = "";
    }

    // Tidies a typed or pasted path: Explorer's "Copy as path" puts it in quotes.
    static string Clean(string path) => path.Trim().Trim('"');

    void Save()
    {
        // Registering the hotkey here, just for a moment, tells whether it's valid and free.
        var error = Hotkey.Register(Handle, hotkeyBox.Text, out var hotkey);
        Hotkey.Unregister(Handle);
        if (error != null)
        {
            MessageBox.Show(this, error, Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        Settings.Hotkey = hotkey.ToString();
        Settings.LightWallpaper = Clean(lightBox.Text);
        Settings.DarkWallpaper = Clean(darkBox.Text);
        DialogResult = DialogResult.OK;
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        Activate();   // opened from the tray menu, it can otherwise come up behind other windows
    }
}

[ComImport, Guid("B92B56A9-8B55-4E14-9A89-0199BBB6F93B"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IDesktopWallpaper
{
    void SetWallpaper([MarshalAs(UnmanagedType.LPWStr)] string? monitorID, [MarshalAs(UnmanagedType.LPWStr)] string wallpaper);
}
