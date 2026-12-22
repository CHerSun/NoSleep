using NoSleep.Properties;
using System;
using System.ComponentModel;
using System.Linq;
using System.Windows.Forms;

namespace NoSleep
{
    /// <summary>
    /// UI shell: tray icon + context menu. Holds no prevention logic - user actions are
    /// written into the settings and pushed into the <see cref="SleepController"/>, and all
    /// visuals are re-rendered from the controller's StateChanged event (one-way data flow).
    /// </summary>
    internal class TrayIcon : ApplicationContext
    {
        // --- UI elements ---
        private NotifyIcon _trayIcon;
        private ToolStripMenuItem _menuItem_ConfigureApps;
        private ToolStripMenuItem _menuItem_Enabled;
        private ToolStripMenuItem _menuItem_DisplayRequired;
        private ToolStripMenuItem _menuItem_BlockLidSleep;
        private ToolStripMenuItem _menuItem_SimulateActivity;
        private readonly ToolStripMenuItem[] _sub_SimulateActivity = new ToolStripMenuItem[4];
        private ToolStripMenuItem _menuItem_AutoStart;
        private ToolStripMenuItem _menuItem_RememberEnabledState;
        // --- Timers ---
        /// <summary> While the inactive icon is shown: watches the Windows color mode to keep the "zzz" visible on dark taskbars. </summary>
        private readonly Timer _themeWatchTimer;
        /// <summary> Cadence of <see cref="_themeWatchTimer"/>; matches the app's other timers. </summary>
        private const int ThemePollIntervalMs = 10000;
        // --- Runtime state ---
        /// <summary> Last taskbar color mode answer; the poll tick compares against it to skip redundant updates. </summary>
        private bool? _taskbarLight;

        // --- domains ---
        private readonly SleepController _controller;
        private readonly AppMonitor _appMonitor;

        /// <summary> User-controlled watched apps list. </summary>
        public BindingList<AppEntry> WatchedApps { get; }

        #region USER SETTINGS (persisted) - thin wrappers: persist + feed the controller
        /// <summary> Whether the app is enabled at all. </summary>
        public bool UserEnabled
        {
            get => Settings.Default.EnabledState;
            set
            {
                if (Settings.Default.EnabledState == value)
                    return;
                Settings.Default.EnabledState = value;
                Settings.Default.Save();
                _controller.SetUserEnabled(value);
            }
        }
        /// <summary> Whether the user wants to persist the enabled state between reruns. </summary>
        public bool UserPersistEnabled
        {
            get => Settings.Default.SaveEnabledState;
            set
            {
                if (Settings.Default.SaveEnabledState == value)
                    return;
                Settings.Default.SaveEnabledState = value;
                Settings.Default.Save();
            }
        }
        /// <summary> Whether apps watching is enabled at all. </summary>
        public bool UserWatchingEnabled
        {
            get => Settings.Default.WatchedAppsEnabled;
            set
            {
                if (Settings.Default.WatchedAppsEnabled == value)
                    return;
                Settings.Default.WatchedAppsEnabled = value;
                Settings.Default.Save();
                SyncWatching();
            }
        }
        /// <summary> Apps watch mode: 0 = prevent while any listed app is running (the 1.4.x rule),
        /// 1 = only while a listed app is in the foreground. Persisted as an int; invalid
        /// hand-edited values fall back to the default mode. </summary>
        public WatchMode UserWatchMode
        {
            get => ValidatedWatchMode();
            set
            {
                if (ValidatedWatchMode() == value)
                    return;
                Settings.Default.WatchedAppsMode = (int)value;
                Settings.Default.Save();
                _controller.SetWatchMode(value);
            }
        }
        /// <summary> Whether the display is kept on while prevention is active. </summary>
        public bool UserKeepScreenOn
        {
            get => Settings.Default.DisplayRequired;
            set
            {
                if (Settings.Default.DisplayRequired == value)
                    return;
                Settings.Default.DisplayRequired = value;
                Settings.Default.Save();
                _controller.SetKeepScreenOn(value);
            }
        }
        /// <summary> Whether closing the lid must not put the machine to sleep while prevention
        /// is active (any machine with a lid, both sleep modes; lid-less machines show a
        /// disabled "No lid detected" line instead of this item). </summary>
        public bool UserBlockLidSleep
        {
            get => Settings.Default.BlockLidSleep;
            set
            {
                if (Settings.Default.BlockLidSleep == value)
                    return;
                Settings.Default.BlockLidSleep = value;
                Settings.Default.Save();
                _controller.SetBlockLidSleep(value);
            }
        }
        /// <summary> Activity simulation mode: 0 = off, 1 = prevent sleep attempts (Modern
        /// Standby only; away mode covers every classic trigger), 2 = simulate user presence
        /// (invisible), 3 = move the mouse (visible). Persisted as an int; invalid hand-edited
        /// values fall back to Off. </summary>
        public int UserSimulateActivity
        {
            get => (int)ValidatedActivity();
            set
            {
                int current = (int)ValidatedActivity();
                if (current == value)
                    return;
                Settings.Default.SimulateActivity = value;
                Settings.Default.Save();
                _controller.SetActivity(ValidatedActivity());
            }
        }

        private ActivityMode ValidatedActivity()
        {
            var mode = (ActivityMode)Settings.Default.SimulateActivity;
            return Enum.IsDefined(typeof(ActivityMode), mode) ? mode : ActivityMode.Off;
        }

        private WatchMode ValidatedWatchMode()
        {
            var mode = (WatchMode)Settings.Default.WatchedAppsMode;
            return Enum.IsDefined(typeof(WatchMode), mode) ? mode : WatchMode.AnyRunning;
        }
        public bool UserAutoStart
        {
            get => Tools.AutostartCheck();
            set
            {
                if (value)
                    Tools.AutostartEnable();
                else
                    Tools.AutostartDisable();
            }
        }
        #endregion

        #region EFFECTIVE STATES (read-only for UI)
        /// <summary> If we effectively prevent sleep right now? </summary>
        public bool EffectivePreventSleep => _controller.EffectivePreventSleep;
        /// <summary> If Apps watching feature is active right now? </summary>
        public bool IsWatchingFeatureActive =>
            Settings.Default.WatchedAppsEnabled && WatchedApps.Count > 0;
        #endregion

        // CONSTRUCTOR

        public TrayIcon()
        {
            // FIX: Initialize apps list, if it is not initialized (C# has it at null, if not initialized)
            if (Settings.Default.WatchedApps == null)
                Settings.Default.WatchedApps = new System.Collections.Specialized.StringCollection();

            // Self-heal a lid override left behind by a crashed previous run, before anything arms it again.
            LidOverride.Heal();

            // Load watched apps from settings; persist on every change
            WatchedApps = new BindingList<AppEntry>(AppsConfig.Load());
            WatchedApps.ListChanged += (s, e) =>
            {
                AppsConfig.Save(WatchedApps.ToList());
                SyncWatching(); // list edits may toggle the watching feature on/off
            };

            // Initialize the taskbar color mode watcher (runs only while the inactive icon is shown)
            _themeWatchTimer = new Timer { Interval = ThemePollIntervalMs };
            _themeWatchTimer.Tick += ThemeWatchTimer_Tick;

            // Initialize application
            Application.ApplicationExit += OnApplicationExit;
            InitializeComponent();
            _trayIcon.Visible = true;

            // Domains. Wired after the UI exists: state transitions below refresh the menu and icon.
            // Routing: Modern Standby machines get the S0 backend, everything else keeps the classic one.
            // Interval settings are read once here (startup), like every other setting.
            _appMonitor = new AppMonitor(WatchedApps, Settings.Default.WatchAppsIntervalMs);
            var backend = PowerPlatform.SleepMode == SleepMode.ModernStandby
                ? (ISleepBackend)new ModernStandbyBackend(Settings.Default.RefreshIntervalMs,
                                                           Settings.Default.JiggleIntervalMs,
                                                           Settings.Default.JiggleJitterPercent)
                : new ExecutionStateBackend(Settings.Default.RefreshIntervalMs,
                                            Settings.Default.JiggleIntervalMs,
                                            Settings.Default.JiggleJitterPercent);
            _controller = new SleepController(backend, _appMonitor);
            _controller.SetWatchMode(ValidatedWatchMode()); // before the UI subscribes: only the mode is set here
            _controller.StateChanged += (s, e) => RefreshFromState();

            // Apply initial state. The null guards mean "the capability exists on this machine"
            // (lid override needs a lid); activity simulation works everywhere. Order matters only
            // in that SetUserEnabled/SyncWatching below gate the app scanner (optimistic while off
            // - see AppMonitor); Apply evaluates.
            _controller.SetKeepScreenOn(Settings.Default.DisplayRequired);
            if (_menuItem_BlockLidSleep != null)
                _controller.SetBlockLidSleep(Settings.Default.BlockLidSleep);
            _controller.SetActivity(ValidatedActivity());
            // BEHAVIOR: initial Enabled state depends on the user preference for persistence between restarts.
            _controller.SetUserEnabled(!Settings.Default.SaveEnabledState || Settings.Default.EnabledState);
            SyncWatching();
            _controller.Apply();
        }

        private void InitializeComponent()
        {
            // Initialize Tray icon
            _trayIcon = new NotifyIcon
            {
                Text = Settings.Default.AppName,
                Icon = Resources.TrayIcon
            };
            _trayIcon.Click += Click_TrayIcon;

            // Create tray menu items
            var _MenuItem_Close = new ToolStripMenuItem(Strings.TrayMenu_Close);
            _MenuItem_Close.Click += (e, s) => Application.Exit();

            _menuItem_AutoStart = new ToolStripMenuItem(Strings.TrayMenu_Autostart)
            {
                Checked = UserAutoStart,
                ToolTipText = Strings.Tooltip_Autostart
            };
            _menuItem_AutoStart.Click += Click_AutoStart;

            _menuItem_RememberEnabledState = new ToolStripMenuItem(Strings.TrayMenu_RememberState)
            {
                Checked = UserPersistEnabled,
                ToolTipText = Strings.Tooltip_RememberState
            };
            _menuItem_RememberEnabledState.Click += Click_SaveEnabledState;

            _menuItem_ConfigureApps = new ToolStripMenuItem(Strings.TrayMenu_ConfigureApps)
            {
                Checked = IsWatchingFeatureActive,
                ToolTipText = Strings.Tooltip_ConfigureApps
            };
            _menuItem_ConfigureApps.Click += Click_ConfigureApps;

            _menuItem_Enabled = new ToolStripMenuItem(Strings.TrayMenu_Enabled)
            {
                Checked = !Settings.Default.SaveEnabledState || Settings.Default.EnabledState,
                ToolTipText = Strings.Tooltip_Enabled
            };
            _menuItem_Enabled.Click += Click_Enabled;

            _menuItem_DisplayRequired = new ToolStripMenuItem(Strings.TrayMenu_KeepScreenOn)
            {
                Checked = Settings.Default.DisplayRequired,
                ToolTipText = Strings.Tooltip_KeepScreenOn
            };
            _menuItem_DisplayRequired.Click += Click_DisplayRequired;

            // "Block sleep on lid close" exists wherever it does something: on a lid, in both
            // sleep modes (the power-scheme write is sleep-mode-agnostic). Lid-less machines get
            // a disabled placeholder instead, so the option's absence explains itself and the
            // menu shape stays the same on every device.
            if (PowerPlatform.LidPresent)
            {
                _menuItem_BlockLidSleep = new ToolStripMenuItem(Strings.TrayMenu_BlockLidSleep)
                {
                    Checked = Settings.Default.BlockLidSleep,
                    ToolTipText = Strings.Tooltip_BlockLidSleep
                };
                _menuItem_BlockLidSleep.Click += Click_BlockLidSleep;
            }
            var lidItem = _menuItem_BlockLidSleep ?? new ToolStripMenuItem(Strings.TrayMenu_NoLidDetected)
            {
                Enabled = false, // grayed on purpose: a real capability failure, not an app state
                ToolTipText = Strings.Tooltip_NoLidDetected
            };

            // Activity simulation: the continuous presence modes are plain SendInput and work
            // on any machine; the event-driven "prevent sleep attempts" mode only exists on
            // Modern Standby, where sleep triggers survive power requests. The parent tooltip
            // states the why (the S0 battery cliff being the killer case); each choice carries
            // its own short descriptive tooltip.
            _sub_SimulateActivity[0] = new ToolStripMenuItem(Strings.TrayMenu_SimulateActivityOff)
            { ToolTipText = Strings.Tooltip_SimulateActivityOff };
            if (PowerPlatform.SleepMode == SleepMode.ModernStandby)
                _sub_SimulateActivity[1] = new ToolStripMenuItem(Strings.TrayMenu_SimulateActivityPrevent)
                { ToolTipText = Strings.Tooltip_SimulateActivityPrevent };
            _sub_SimulateActivity[2] = new ToolStripMenuItem(Strings.TrayMenu_SimulateActivityPresence)
            { ToolTipText = Strings.Tooltip_SimulateActivityPresence };
            _sub_SimulateActivity[3] = new ToolStripMenuItem(Strings.TrayMenu_SimulateActivityReal)
            { ToolTipText = Strings.Tooltip_SimulateActivityReal };
            for (int mode = 0; mode < _sub_SimulateActivity.Length; mode++)
            {
                if (_sub_SimulateActivity[mode] == null)
                    continue;
                int captured = mode; // closure per item
                _sub_SimulateActivity[mode].Click += (s, e) => UserSimulateActivity = captured;
            }
            _menuItem_SimulateActivity = new ToolStripMenuItem(Strings.TrayMenu_SimulateActivity)
            {
                ToolTipText = Strings.Tooltip_SimulateActivity
            };
            _menuItem_SimulateActivity.DropDownItems.AddRange(
                _sub_SimulateActivity.Where(item => item != null).ToArray());

            // Sleep-mode indicator: non-interactive info line at the very top (issue #8).
            // The mode cannot change without a reboot, so the text is fixed for the run.
            var modeText = PowerPlatform.SleepMode == SleepMode.ModernStandby ? Strings.TrayMenu_SleepModeModern
                        : PowerPlatform.SleepMode == SleepMode.Classic ? Strings.TrayMenu_SleepModeClassic
                        : Strings.TrayMenu_SleepModeUnknown;
            var modeIndicator = new ToolStripControlHost(new Label
            {
                Text = modeText,
                AutoSize = true,
                Enabled = false, // grayed on purpose: informational, not interactive
                Margin = new Padding(8, 4, 8, 4)
            });

            // Initialize context menu with created items. Order: the sleep-mode indicator,
            // then the sleep-behavior options (lid first - the most sleep-mode-coupled one,
            // and its disabled "No lid detected" placeholder then sits at the group's edge),
            // then app watching as its own group, then app lifecycle settings with the master
            // switch closing the actable region, and Close under the final separator.
            _trayIcon.ContextMenuStrip = new ContextMenuStrip();
            _trayIcon.ContextMenuStrip.Items.Add(modeIndicator);
            _trayIcon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            _trayIcon.ContextMenuStrip.Items.Add(lidItem);
            _trayIcon.ContextMenuStrip.Items.Add(_menuItem_DisplayRequired);
            _trayIcon.ContextMenuStrip.Items.Add(_menuItem_SimulateActivity);
            _trayIcon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            _trayIcon.ContextMenuStrip.Items.Add(_menuItem_ConfigureApps);
            _trayIcon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            _trayIcon.ContextMenuStrip.Items.Add(_menuItem_AutoStart);
            _trayIcon.ContextMenuStrip.Items.Add(_menuItem_RememberEnabledState);
            _trayIcon.ContextMenuStrip.Items.Add(_menuItem_Enabled);
            _trayIcon.ContextMenuStrip.Items.Add(new ToolStripSeparator());
            _trayIcon.ContextMenuStrip.Items.Add(_MenuItem_Close);
        }

        /// <summary> Feed the watching-feature state (enabled setting + non-empty list) into the controller. </summary>
        private void SyncWatching()
        {
            _controller.SetWatchingActive(IsWatchingFeatureActive);
            RefreshFromState(); // the checked state of "Configure apps" depends on the list too
        }

        /// <summary> The single UI render: menu checked states, icon and the theme watcher - all from the current state. </summary>
        private void RefreshFromState()
        {
            _menuItem_Enabled.Checked = _controller.UserEnabled;
            _menuItem_DisplayRequired.Checked = _controller.KeepScreenOn;
            _menuItem_ConfigureApps.Checked = IsWatchingFeatureActive;
            // The tooltip names the rule in effect (a listed app running, or one in the foreground).
            _menuItem_ConfigureApps.ToolTipText = _controller.WatchMode == WatchMode.Foreground
                ? Strings.Tooltip_ConfigureAppsForeground
                : Strings.Tooltip_ConfigureApps;
            if (_menuItem_BlockLidSleep != null)
            {
                _menuItem_BlockLidSleep.Checked = _controller.BlockLidSleep;
                // Principle: menu items are ALWAYS reconfigurable; behavior is gated on the
                // user-enabled state, not the menu. The item grays out only for a real refusal:
                // the override is wanted AND the power APIs rejected it while prevention was
                // active. "Not applied right now because NoSleep is disabled" is normal and
                // must never disable the item - the setting applies on the next enable.
                _menuItem_BlockLidSleep.Enabled = !_controller.BlockLidSleep || !_controller.LidOverrideFailed;
            }
            for (int mode = 0; mode < _sub_SimulateActivity.Length; mode++)
            {
                if (_sub_SimulateActivity[mode] != null) // slot 1 is S0-only and null elsewhere
                    _sub_SimulateActivity[mode].Checked = (int)_controller.Activity == mode;
            }

            // The color mode watcher is only needed while the inactive icon is displayed.
            _themeWatchTimer.Enabled = !EffectivePreventSleep;
            if (EffectivePreventSleep)
                _trayIcon.Icon = Resources.TrayIcon;
            else
                UpdateInactiveTrayIcon();
        }

        // PRIVATE EVENT HANDLERS
        /// <summary> Tray icon click (the icon ITSELF) - enable/disable global state.</summary>
        private void Click_TrayIcon(object sender, EventArgs e)
        {
            var e2 = e as MouseEventArgs;
            if (e2 != null && e2.Button == MouseButtons.Left)
                UserEnabled = !UserEnabled;
        }

        /// <summary> Click on "Enabled" menu item - toggle the enabled state.</summary>
        private void Click_Enabled(object sender, EventArgs e)
        {
            UserEnabled = !UserEnabled;
        }

        /// <summary> Click on "Keep screen on" menu item - toggle the display required flag.</summary>
        private void Click_DisplayRequired(object sender, EventArgs e)
        {
            UserKeepScreenOn = !UserKeepScreenOn;
        }

        /// <summary> Click on "Block sleep on lid close" menu item - toggle the lid override.</summary>
        private void Click_BlockLidSleep(object sender, EventArgs e)
        {
            UserBlockLidSleep = !UserBlockLidSleep;
        }

        /// <summary> Click on "Configure apps" menu item - show the form to adjust the apps watch list. </summary>
        private void Click_ConfigureApps(object sender, EventArgs e)
        {
            using (var configForm = new ConfigureAppsForm(this))
                configForm.ShowDialog();
        }

        /// <summary> Click on "Autostart at login" menu item - toggle the autostart state and update the menu item accordingly.</summary>
        private void Click_AutoStart(object sender, EventArgs e)
        {
            UserAutoStart = !_menuItem_AutoStart.Checked;
            // Refresh menu item checked state from the actual AutoStart state (if the program was able to change it).
            _menuItem_AutoStart.Checked = UserAutoStart;
        }

        /// <summary> Click on "Remember enabled state" menu item - toggle the persistence of the enabled state.</summary>
        private void Click_SaveEnabledState(object sender, EventArgs e)
        {
            UserPersistEnabled = !UserPersistEnabled;
            _menuItem_RememberEnabledState.Checked = UserPersistEnabled;
        }

        /// <summary> On application exit - hide tray icon and release everything the domains asserted.</summary>
        private void OnApplicationExit(object sender, EventArgs e)
        {
            _trayIcon.Visible = false;
            _controller.Dispose();
            _themeWatchTimer.Dispose();
        }

        /// <summary> Taskbar color mode tick - refresh the inactive icon if the user switched light/dark theme.</summary>
        private void ThemeWatchTimer_Tick(object sender, EventArgs e)
        {
            // Skip the icon update while the theme answer is unchanged (the icon is re-applied on every state change anyway).
            if (!EffectivePreventSleep && _taskbarLight != WinU.IsTaskbarLightTheme())
                UpdateInactiveTrayIcon();
        }

        /// <summary> Sets the inactive ("zzz") tray icon, white on dark taskbars so it stays visible (issue #16).
        /// Always applies: the enabled state overwrites the icon, so it must be re-set on every transition into the inactive state. </summary>
        private void UpdateInactiveTrayIcon()
        {
            _taskbarLight = WinU.IsTaskbarLightTheme();
            _trayIcon.Icon = _taskbarLight.Value ? Resources.TrayIconInactive : Resources.TrayIconInactiveWhite;
        }
    }
}
