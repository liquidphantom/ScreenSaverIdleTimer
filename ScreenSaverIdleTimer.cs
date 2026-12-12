using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using Windows.Media;
using Windows.Media.Control;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (args.Length == 1 && NativeMonitor.IsWorkerCommand(args[0]))
                return NativeMonitor.RunWorker(args[0]);

            if (args.Length == 1 && args[0] == "--check")
            {
                using (new InputWindow(delegate { }))
                using (var legacy = new NativeMonitor(NativeMonitor.LegacyCommand))
                using (var media = new NativeMonitor(NativeMonitor.MediaCommand))
                {
                    new ControllerActivity().Read();
                    var timeout = Stopwatch.StartNew();
                    while (timeout.Elapsed < TimeSpan.FromSeconds(10))
                    {
                        legacy.Update();
                        media.Update();
                        if (legacy.HasSample && media.HasSample)
                            return 0;
                        Thread.Sleep(75);
                    }
                    return 1;
                }
            }

            bool firstInstance;
            using (var instance = new Mutex(true, @"Local\ScreenSaverIdleTimer-1A9A33", out firstInstance))
            {
                if (!firstInstance)
                {
                    MessageBox.Show("Screensaver Idle Timer is already running in the notification area.", "Screen Saver Idle Timer");
                    return 0;
                }

                Application.EnableVisualStyles();
                using (var timer = new SaverContext())
                    Application.Run(timer);
            }
            return 0;
        }
        catch (Exception error)
        {
            if (args.Length == 0)
                MessageBox.Show(error.Message, "Screensaver Idle Timer", MessageBoxButtons.OK, MessageBoxIcon.Error);
            else
                Console.Error.WriteLine(error);
            return 1;
        }
    }
}

internal sealed class SaverContext : ApplicationContext
{
    private const string AppName = "Screensaver Idle Timer";
    private const string StartupName = "ScreenSaverIdleTimer";
    private const string StartupKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private static readonly long SaverFocusTimeout = 2 * Stopwatch.Frequency;
    private readonly InputWindow input;
    private readonly System.Windows.Forms.Timer timer;
    private readonly ContextMenuStrip menu;
    private readonly NotifyIcon tray;
    private readonly ToolStripMenuItem pause;
    private readonly Stopwatch idle = Stopwatch.StartNew();
    private readonly ControllerActivity controllers = new ControllerActivity();
    private readonly NativeMonitor legacy = new NativeMonitor(NativeMonitor.LegacyCommand);
    private readonly NativeMonitor media = new NativeMonitor(NativeMonitor.MediaCommand);
    private SaverSettings settings = new SaverSettings();
    private Process saver;
    private IntPtr foregroundBeforeSaver;
    private long saverFocusDeadline;
    private bool sawInput;
    private bool testing;
    private bool desktopAvailable;
    private long nextDesktopCheck;

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll")]
    private static extern bool AllowSetForegroundWindow(int processId);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    internal SaverContext()
    {
        input = new InputWindow(RecordActivity);

        menu = new ContextMenuStrip();
        menu.Items.Add("Test in 10 seconds", null, Test);
        menu.Items.Add("Windows screen saver settings", null, delegate
        {
            Process.Start("control.exe", "desk.cpl,,@screensaver");
        });
        pause = new ToolStripMenuItem("Pause") { CheckOnClick = true };
        pause.CheckedChanged += delegate { idle.Restart(); };
        menu.Items.Add(pause);
        var startup = new ToolStripMenuItem("Run at sign-in") { Checked = StartupIsEnabled() };
        startup.Click += delegate { ToggleStartup(startup); };
        menu.Items.Add(startup);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("Exit", null, delegate { ExitThread(); });

        tray = new NotifyIcon { Icon = SystemIcons.Application, Text = AppName, ContextMenuStrip = menu, Visible = true };
        timer = new System.Windows.Forms.Timer { Interval = 75 };
        timer.Tick += OnTick;
        timer.Start();
    }

    private void Test(object sender, EventArgs e)
    {
        settings = SaverSettings.Read();
        if (!settings.Enabled)
        {
            Notify("Select and enable a screensaver in Windows Screen Saver Settings first.");
            return;
        }
        pause.Checked = false;
        testing = true;
        idle.Restart();
        Notify("Test armed. Keyboard, mouse or controller input restarts the 10-second countdown.");
    }

    private void RecordActivity()
    {
        sawInput = true;
        idle.Restart();
        saverFocusDeadline = 0;
    }

    private void OnTick(object sender, EventArgs e)
    {
        legacy.Update();
        media.Update();
        bool legacyActivity = legacy.TakeActivity();

        if (saver != null)
        {
            if (saver.HasExited)
            {
                saver.Dispose();
                saver = null;
                saverFocusDeadline = 0;
                idle.Restart();
            }
            else if (saverFocusDeadline != 0)
                TryFocusSaver();
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (now >= nextDesktopCheck)
        {
            desktopAvailable = InputWindow.IsDesktopAvailable();
            settings = SaverSettings.Read();
            nextDesktopCheck = now + Stopwatch.Frequency / 2;
        }
        if (pause.Checked || !desktopAvailable || !settings.Enabled || media.Active)
        {
            idle.Restart();
            return;
        }
        if (controllers.Read() || legacyActivity)
            RecordActivity();
        TimeSpan timeout = TimeSpan.FromSeconds(testing ? 10 : settings.Seconds);
        if ((!sawInput && !testing) || idle.Elapsed < timeout || media.WaitingForFirstSample || SaverSettings.IsRunning)
            return;
        if (!InputWindow.IsDesktopAvailable())
        {
            idle.Restart();
            return;
        }

        testing = false;
        idle.Restart();
        try
        {
            if (settings.Secure)
            {
                if (!SaverSettings.LockWorkStation())
                    throw new Win32Exception();
                return;
            }
            foregroundBeforeSaver = GetForegroundWindow();
            saver = Process.Start(new ProcessStartInfo(settings.Path, "/s") { UseShellExecute = false });
            if (saver == null)
                throw new InvalidOperationException("Windows did not start the selected screensaver.");

            AllowSetForegroundWindow(saver.Id);
            saverFocusDeadline = Stopwatch.GetTimestamp() + SaverFocusTimeout;
        }
        catch (Exception error)
        {
            pause.Checked = true;
            Notify(error.Message);
        }
    }

    private void TryFocusSaver()
    {
        IntPtr foreground = GetForegroundWindow();
        uint foregroundProcessId = 0;
        if (foreground != IntPtr.Zero)
            GetWindowThreadProcessId(foreground, out foregroundProcessId);

        if (Stopwatch.GetTimestamp() >= saverFocusDeadline || foregroundProcessId == saver.Id
            || (foreground != IntPtr.Zero && foreground != foregroundBeforeSaver))
        {
            saverFocusDeadline = 0;
            return;
        }

        // The launched process may take a few ticks to create its full-screen window.
        saver.Refresh();
        IntPtr window = saver.MainWindowHandle;
        if (window != IntPtr.Zero && InputWindow.IsDesktopAvailable())
            SetForegroundWindow(window);
    }

    private void Notify(string message)
    {
        tray.ShowBalloonTip(4000, AppName, message, ToolTipIcon.Info);
    }

    private static string StartupCommand()
    {
        return "\"" + Application.ExecutablePath + "\"";
    }

    private static bool StartupIsEnabled()
    {
        try
        {
            using (var key = Registry.CurrentUser.OpenSubKey(StartupKey))
            {
                return key != null && String.Equals(key.GetValue(StartupName) as string, StartupCommand(),
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        catch (System.Security.SecurityException) { return false; }
        catch (UnauthorizedAccessException) { return false; }
    }

    private void ToggleStartup(ToolStripMenuItem item)
    {
        try
        {
            using (var key = Registry.CurrentUser.CreateSubKey(StartupKey))
            {
                if (item.Checked)
                    key.DeleteValue(StartupName, false);
                else
                    key.SetValue(StartupName, StartupCommand(), RegistryValueKind.String);
            }
            item.Checked = !item.Checked;
        }
        catch (Exception error)
        {
            Notify(error.Message);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            timer.Dispose();
            legacy.Dispose();
            media.Dispose();
            tray.Dispose();
            menu.Dispose();
            input.Dispose();
            if (saver != null)
                saver.Dispose();
        }
        base.Dispose(disposing);
    }
}

internal sealed class SaverSettings
{
    internal string Path;
    internal uint Seconds;
    internal bool Secure;
    internal bool Enabled { get { return Path != null && Seconds > 0; } }
    internal static bool IsRunning { get { uint value; return ReadParameter(0x72, out value) && value != 0; } }

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint param, out uint value, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    internal static extern bool LockWorkStation();

    private static bool ReadParameter(uint action, out uint value)
    {
        return SystemParametersInfo(action, 0, out value, 0);
    }

    internal static SaverSettings Read()
    {
        var settings = new SaverSettings();
        uint active, secure;
        if (!ReadParameter(0x10, out active) || active == 0
            || !ReadParameter(0x0E, out settings.Seconds) || !ReadParameter(0x76, out secure))
            return settings;
        settings.Secure = secure != 0;
        try
        {
            string selected = ReadSelection(@"Software\Policies\Microsoft\Windows\Control Panel\Desktop")
                ?? ReadSelection(@"Control Panel\Desktop");
            if (String.IsNullOrWhiteSpace(selected))
                return settings;
            selected = Environment.ExpandEnvironmentVariables(selected.Trim().Trim('"'));
            if (!System.IO.Path.IsPathRooted(selected))
                selected = System.IO.Path.Combine(Environment.SystemDirectory, selected);
            if (String.Equals(System.IO.Path.GetExtension(selected), ".scr", StringComparison.OrdinalIgnoreCase)
                && File.Exists(selected))
                settings.Path = selected;
        }
        catch (System.Security.SecurityException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        return settings;
    }

    private static string ReadSelection(string location)
    {
        using (var key = Registry.CurrentUser.OpenSubKey(location))
            return key == null ? null : key.GetValue("SCRNSAVE.EXE") as string;
    }
}

// Native controller and media calls have both caused process-terminating faults.
// Keep each probe in its own process so the timer can continue if either one fails.
internal sealed class NativeMonitor : IDisposable
{
    internal const string LegacyCommand = "--monitor-legacy";
    internal const string MediaCommand = "--monitor-media";
    private const string ActiveSample = "active";
    private const string InactiveSample = "inactive";
    private static readonly long ResponseTimeout = 10 * Stopwatch.Frequency;
    private static readonly long RetryDelay = 15 * Stopwatch.Frequency;

    private readonly string command;
    private Worker worker;
    private long retryAt;

    internal NativeMonitor(string command)
    {
        this.command = command;
    }

    internal bool Active { get { return worker != null && worker.State == ActiveSample; } }
    internal bool HasSample { get { return worker != null && worker.State != null; } }
    internal bool WaitingForFirstSample { get { return worker != null && !HasSample; } }

    internal bool TakeActivity()
    {
        return worker != null && worker.TakeActivity();
    }

    internal void Update()
    {
        long now = Stopwatch.GetTimestamp();
        if (worker != null)
        {
            if (!worker.HasExited && now - worker.LastResponse < ResponseTimeout)
                return;

            Dispose();
            retryAt = now + RetryDelay;
        }
        if (now < retryAt)
            return;

        worker = new Worker(command);
        try
        {
            worker.Start();
        }
        catch (Exception error) when (error is Win32Exception || error is InvalidOperationException)
        {
            Dispose();
            retryAt = now + RetryDelay;
        }
    }

    public void Dispose()
    {
        if (worker == null)
            return;

        worker.Dispose();
        worker = null;
    }

    internal static bool IsWorkerCommand(string command)
    {
        return command == LegacyCommand || command == MediaCommand;
    }

    internal static int RunWorker(string command)
    {
        if (!Console.IsInputRedirected || !Console.IsOutputRedirected)
            return 1;

        // The pipe closes even if the tray process exits unexpectedly.
        var parentWatcher = new Thread(delegate()
        {
            Console.OpenStandardInput().ReadByte();
            Environment.Exit(0);
        }) { IsBackground = true };
        parentWatcher.Start();

        var legacy = command == LegacyCommand ? new LegacyControllerActivity() : null;
        var media = command == MediaCommand ? new MediaPlayback() : null;
        while (true)
        {
            bool active = legacy != null ? legacy.Read() : Task.Run(media.ReadAsync).GetAwaiter().GetResult();
            Console.WriteLine(active ? ActiveSample : InactiveSample);
            Console.Out.Flush();
            Thread.Sleep(legacy != null ? 75 : 1000);
        }
    }

    private sealed class Worker : IDisposable
    {
        private readonly Process process;
        private long lastResponse = Stopwatch.GetTimestamp();
        private volatile string state;
        private int activity;
        private bool started;

        internal Worker(string command)
        {
            process = new Process
            {
                StartInfo = new ProcessStartInfo(Application.ExecutablePath, command)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardInput = true,
                    RedirectStandardOutput = true
                }
            };
            process.OutputDataReceived += ReceiveSample;
        }

        internal long LastResponse { get { return Interlocked.Read(ref lastResponse); } }
        internal string State { get { return state; } }
        internal bool HasExited { get { return process.HasExited; } }

        internal void Start()
        {
            started = process.Start();
            if (!started)
                throw new InvalidOperationException("The monitor did not start.");
            process.BeginOutputReadLine();
        }

        private void ReceiveSample(object sender, DataReceivedEventArgs e)
        {
            if (e.Data != ActiveSample && e.Data != InactiveSample)
                return;

            Interlocked.Exchange(ref lastResponse, Stopwatch.GetTimestamp());
            state = e.Data;
            if (e.Data == ActiveSample)
                Interlocked.Exchange(ref activity, 1);
        }

        internal bool TakeActivity()
        {
            return Interlocked.Exchange(ref activity, 0) != 0;
        }

        public void Dispose()
        {
            try
            {
                if (started)
                {
                    process.StandardInput.Close();
                    if (!process.HasExited)
                        process.Kill();
                }
            }
            catch (IOException) { }
            catch (Win32Exception) { }
            catch (InvalidOperationException) { }
            finally
            {
                process.Dispose();
            }
        }
    }
}

internal sealed class MediaPlayback
{
    private GlobalSystemMediaTransportControlsSessionManager manager;

    internal async Task<bool> ReadAsync()
    {
        try
        {
            if (manager == null)
                manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask().ConfigureAwait(false);
            foreach (var session in manager.GetSessions())
            {
                var info = session.GetPlaybackInfo();
                if (info != null && ShouldSuspend(info.PlaybackStatus, info.PlaybackType))
                    return true;
            }
        }
        catch (Exception)
        {
            manager = null;
        }
        return false;
    }

    internal static bool ShouldSuspend(GlobalSystemMediaTransportControlsSessionPlaybackStatus status, MediaPlaybackType? type)
    {
        return status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing
            && (!type.HasValue || type == MediaPlaybackType.Video);
    }
}

internal sealed class ControllerActivity
{
    private const ushort XInputButtonMask = 0xF3FF;
    private const int TriggerThreshold = 30;
    private const int LeftDeadZone = 7849;
    private const int RightDeadZone = 8689;

    private readonly XboxController[] xbox = new XboxController[4];
    private long nextDiscovery;

    [StructLayout(LayoutKind.Sequential)]
    internal struct XInputState
    {
        public uint Packet;
        public ushort Buttons;
        public byte LeftTrigger, RightTrigger;
        public short LeftX, LeftY, RightX, RightY;
    }

    [DllImport("xinput1_4.dll")]
    private static extern uint XInputGetState(uint slot, out XInputState state);

    internal bool Read()
    {
        long now = Stopwatch.GetTimestamp();
        bool discover = now >= nextDiscovery;
        if (discover)
            nextDiscovery = now + Stopwatch.Frequency * 2;

        bool activity = false;
        for (uint slot = 0; slot < xbox.Length; slot++)
        {
            if (!discover && xbox[slot] == null)
                continue;

            XInputState state;
            if (XInputGetState(slot, out state) != 0)
            {
                xbox[slot] = null;
                continue;
            }
            if (xbox[slot] == null)
                xbox[slot] = new XboxController(state);
            if (xbox[slot].Read(state, now))
                activity = true;
        }

        return activity;
    }

    internal static bool XInputIsActive(XInputState state)
    {
        return (state.Buttons & XInputButtonMask) != 0
            || state.LeftTrigger > TriggerThreshold || state.RightTrigger > TriggerThreshold
            || StickIsActive(state.LeftX, state.LeftY, LeftDeadZone)
            || StickIsActive(state.RightX, state.RightY, RightDeadZone);
    }

    private static bool StickIsActive(short x, short y, int deadZone)
    {
        return (long)x * x + (long)y * y > (long)deadZone * deadZone;
    }

    internal sealed class XboxController
    {
        private XInputState baseline;
        private long holdUntil;

        internal XboxController(XInputState state)
        {
            baseline = state;
        }

        internal bool Read(XInputState state, long now)
        {
            bool buttonChanged = ((state.Buttons ^ baseline.Buttons) & XInputButtonMask) != 0;
            bool moved = buttonChanged
                || TriggerMoved(state.LeftTrigger, baseline.LeftTrigger)
                || TriggerMoved(state.RightTrigger, baseline.RightTrigger)
                || StickMoved(state.LeftX, state.LeftY, baseline.LeftX, baseline.LeftY, LeftDeadZone)
                || StickMoved(state.RightX, state.RightY, baseline.RightX, baseline.RightY, RightDeadZone);
            if (moved)
            {
                baseline = state;
                holdUntil = now + 30 * Stopwatch.Frequency;
            }
            return moved || (now < holdUntil && XInputIsActive(state));
        }

        private static bool TriggerMoved(byte value, byte previous)
        {
            return (value > TriggerThreshold) != (previous > TriggerThreshold)
                || (value > TriggerThreshold && Math.Abs(value - previous) >= 12);
        }

        private static bool StickMoved(short x, short y, short previousX, short previousY, int deadZone)
        {
            bool active = StickIsActive(x, y, deadZone);
            return active != StickIsActive(previousX, previousY, deadZone)
                || (active && (Math.Abs(x - previousX) >= 1500 || Math.Abs(y - previousY) >= 1500));
        }
    }
}

internal sealed class LegacyControllerActivity
{
    private const uint ReadAllJoystickControls = 0xFF;
    private const uint HasPov = 0x10;
    private const uint CentredPov = 0xFFFF;
    private static readonly uint JoystickStateSize = (uint)Marshal.SizeOf(typeof(JoystickState));
    private static readonly uint JoystickCapsSize = (uint)Marshal.SizeOf(typeof(JoystickCaps));

    private readonly LegacyController[] legacy = new LegacyController[Math.Min(joyGetNumDevs(), 16u)];
    private long nextDiscovery;

    [StructLayout(LayoutKind.Sequential)]
    internal struct JoystickState
    {
        public uint Size, Flags, X, Y, Z, R, U, V, Buttons, ButtonNumber, Pov, Reserved1, Reserved2;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    internal struct JoystickCaps
    {
        public ushort Manufacturer, Product;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string ProductName;
        public uint XMin, XMax, YMin, YMax, ZMin, ZMax, ButtonCount, MinimumPeriod, MaximumPeriod;
        public uint RMin, RMax, UMin, UMax, VMin, VMax, Flags, MaximumAxes, AxisCount, MaximumButtons;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string RegistryKey;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string OemName;
    }

    [DllImport("winmm.dll")]
    private static extern uint joyGetNumDevs();

    [DllImport("winmm.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint joyGetDevCapsW(UIntPtr slot, out JoystickCaps caps, uint size);

    [DllImport("winmm.dll")]
    private static extern uint joyGetPosEx(uint slot, ref JoystickState state);

    internal bool Read()
    {
        long now = Stopwatch.GetTimestamp();
        bool discover = now >= nextDiscovery;
        if (discover)
            nextDiscovery = now + Stopwatch.Frequency * 2;

        bool activity = false;
        for (uint slot = 0; slot < legacy.Length; slot++)
        {
            if (!discover && legacy[slot] == null)
                continue;

            var state = new JoystickState { Size = JoystickStateSize, Flags = ReadAllJoystickControls };
            if (joyGetPosEx(slot, ref state) != 0)
            {
                legacy[slot] = null;
                continue;
            }
            if (legacy[slot] == null)
            {
                JoystickCaps caps;
                if (joyGetDevCapsW(new UIntPtr(slot), out caps, JoystickCapsSize) != 0)
                    continue;
                legacy[slot] = new LegacyController(caps, state);
            }
            if (legacy[slot].Read(state, now))
                activity = true;
        }
        return activity;
    }

    internal sealed class LegacyController
    {
        private readonly JoystickCaps caps;
        private JoystickState baseline;
        private long holdUntil;

        internal LegacyController(JoystickCaps caps, JoystickState state)
        {
            this.caps = caps;
            baseline = state;
        }

        internal bool Read(JoystickState state, long now)
        {
            // Compare against the last meaningful position so small jitter is ignored
            // and a slowly moved axis still registers once it passes the threshold.
            bool hasPov = (caps.Flags & HasPov) != 0;
            bool povActive = hasPov && state.Pov < CentredPov;
            bool previousPovActive = hasPov && baseline.Pov < CentredPov;
            bool moved = state.Buttons != baseline.Buttons
                || povActive != previousPovActive
                || (povActive && state.Pov != baseline.Pov)
                || AxisMoved(state.X, baseline.X, caps.XMin, caps.XMax)
                || AxisMoved(state.Y, baseline.Y, caps.YMin, caps.YMax)
                || AxisMoved(state.Z, baseline.Z, caps.ZMin, caps.ZMax)
                || AxisMoved(state.R, baseline.R, caps.RMin, caps.RMax)
                || AxisMoved(state.U, baseline.U, caps.UMin, caps.UMax)
                || AxisMoved(state.V, baseline.V, caps.VMin, caps.VMax);
            if (moved)
            {
                baseline = state;
                holdUntil = now + 30 * Stopwatch.Frequency;
            }
            return moved || (now < holdUntil && (state.Buttons != 0 || povActive));
        }

        private static bool AxisMoved(uint position, uint previous, uint min, uint max)
        {
            return max > min && Math.Abs((long)position - previous) > Math.Max(1, (max - min) / 20);
        }
    }
}

internal sealed class InputWindow : NativeWindow, IDisposable
{
    private const int WmInput = 0x00FF;
    private const uint InputSink = 0x00000100;
    private const uint HeaderOnly = 0x10000005;
    private readonly Action activity;

    [StructLayout(LayoutKind.Sequential)]
    private struct InputDevice
    {
        public ushort Page, Usage;
        public uint Flags;
        public IntPtr Window;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputHeader
    {
        public uint Type, Size;
        public IntPtr Device, Parameters;
    }

    private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(InputHeader));

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterRawInputDevices(InputDevice[] devices, uint count, uint size);

    [DllImport("user32.dll")]
    private static extern uint GetRawInputData(IntPtr raw, uint command, out InputHeader header, ref uint size, uint headerSize);

    [DllImport("user32.dll")]
    private static extern IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetUserObjectInformation(IntPtr handle, int index, StringBuilder name, uint bytes, out uint needed);

    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    internal InputWindow(Action activity)
    {
        this.activity = activity;
        CreateHandle(new CreateParams { Caption = "Screen Saver Idle Timer input window" });
        var devices = new[]
        {
            new InputDevice { Page = 1, Usage = 2, Flags = InputSink, Window = Handle },
            new InputDevice { Page = 1, Usage = 6, Flags = InputSink, Window = Handle }
        };
        if (!RegisterRawInputDevices(devices, (uint)devices.Length, (uint)Marshal.SizeOf(typeof(InputDevice))))
        {
            var error = new Win32Exception();
            DestroyHandle();
            throw error;
        }
    }

    protected override void WndProc(ref Message message)
    {
        if (message.Msg == WmInput)
        {
            InputHeader header;
            uint size = HeaderSize;
            if (GetRawInputData(message.LParam, HeaderOnly, out header, ref size, HeaderSize) == HeaderSize
                && (header.Type == 0 || header.Type == 1))
                activity();
        }
        base.WndProc(ref message);
    }

    internal static bool IsDesktopAvailable()
    {
        IntPtr desktop = OpenInputDesktop(0, false, 1);
        if (desktop == IntPtr.Zero)
            return false;

        try
        {
            var name = new StringBuilder(64);
            uint needed;
            return GetUserObjectInformation(desktop, 2, name, (uint)(name.Capacity * 2), out needed)
                && String.Equals(name.ToString(), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            CloseDesktop(desktop);
        }
    }

    public void Dispose()
    {
        DestroyHandle();
    }
}
