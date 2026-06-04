using Microsoft.Win32;
using PBOProtocol;
using PPOBot;
using PPOProtocol;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using MaterialDesignThemes.Wpf;
using PPORise.Utils;

// ReSharper disable once CheckNamespace
namespace PPORise
{
    using PboGameClient = global::PBOProtocol.GameClient;
    #region BLURWINDOW
    internal enum AccentState
    {
        // ReSharper disable once InconsistentNaming
        ACCENT_DISABLED = 0,// ReSharper disable once InconsistentNaming
        ACCENT_ENABLE_GRADIENT = 1,// ReSharper disable once InconsistentNaming
        ACCENT_ENABLE_TRANSPARENTGRADIENT = 2,// ReSharper disable once InconsistentNaming
        ACCENT_ENABLE_BLURBEHIND = 3,// ReSharper disable once InconsistentNaming
        ACCENT_INVALID_STATE = 4
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct AccentPolicy
    {
        public AccentState AccentState;
        public int AccentFlags;
        public int GradientColor;
        public int AnimationId;
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct WindowCompositionAttributeData
    {
        public WindowCompositionAttribute Attribute;
        public IntPtr Data;
        public int SizeOfData;
    }

    internal enum WindowCompositionAttribute
    {
        // ...
        // ReSharper disable once InconsistentNaming
        WCA_ACCENT_POLICY = 19
        // ...
    }
    #endregion

    /// <summary>
    /// Interaction logic for MainWindow.xaml
    /// </summary>
    // ReSharper disable once RedundantExtendsListEntry
    public static class StringExtention //lol...
    {
        public static string Clear(this string value)
        {
            if (value == null) return null;
            value = "";
            return Regex.Replace(value, @"\s+", " ").Trim();
        }
    }
    // ReSharper disable once RedundantExtendsListEntry
    public partial class MainWindow : Window
    {
        #region Custom Window Things
        public static string FirstCharToUpper(string input)
        {
            if (string.IsNullOrEmpty(input))
                return "";
            return input.First().ToString().ToUpper() + input.Substring(1);
        }
        [DllImport("user32.dll")]
        internal static extern int SetWindowCompositionAttribute(IntPtr hwnd, ref WindowCompositionAttributeData data);
        internal void EnableBlur()
        {
            var windowHelper = new WindowInteropHelper(this);

            var accent = new AccentPolicy();
            accent.AccentState = AccentState.ACCENT_ENABLE_BLURBEHIND;

            var accentStructSize = Marshal.SizeOf(accent);

            var accentPtr = Marshal.AllocHGlobal(accentStructSize);
            Marshal.StructureToPtr(accent, accentPtr, false);

            var data = new WindowCompositionAttributeData();
            data.Attribute = WindowCompositionAttribute.WCA_ACCENT_POLICY;
            data.SizeOfData = accentStructSize;
            data.Data = accentPtr;

            SetWindowCompositionAttribute(windowHelper.Handle, ref data);

            Marshal.FreeHGlobal(accentPtr);
        }

        private void PPORiseWindow_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.LeftButton == MouseButtonState.Pressed)
            {
                DragMove();
            }

        }

        private void CloseButton_Click(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void PPORiseWindow_Loaded(object sender, RoutedEventArgs e)
        {
            EnableBlur();
        }

        private void MaximizeButton_Click(object sender, RoutedEventArgs e)
        {
            if (WindowState == WindowState.Maximized)
            {
                WindowState = WindowState.Normal;
                btnMaximizeIcon.Kind = MahApps.Metro.IconPacks.PackIconMaterialKind.WindowMaximize;
                btnMaximizeTT.Text = "Maximize";
            }
            else
            {
                WindowState = WindowState.Maximized;
                btnMaximizeIcon.Kind = MahApps.Metro.IconPacks.PackIconMaterialKind.WindowRestore;
                btnMaximizeTT.Text = "Restore Down";
            }
        }

        private void MinimizeButton_Click(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }
        #endregion
        public BotClient Bot { get; }

        public TeamView Team { get; }
        public MapDebugView MapDebug { get; }
        public MapInteractView MapInteract { get; }
        public DebugLogView DebugLog { get; }
        public ChatCommandsView ChatCommandsView { get; }
        public InventoryView Inventory { get; }
        public BattleStatView BattleStat { get; }
        public MoveLearnView MoveLearn { get; }
        public MoveForgetView MoveForget { get; }
        public BattleConfigureView BattleConfigure { get; }
        public PlayersView Players { get; }
        private FileLogger FileLog { get; }
        private List<TabView> _views = new List<TabView>();

        DateTime _refreshPlayers;
        int _refreshPlayersDelay;

        private struct TabView
        {
            public ContentControl Content { get; set; }
            public ListViewItem Button { get; set; }
        }

        private PboGameClient _pboUiHook;

        /// <summary>Muted blue-gray for <see cref="PBOProtocol.GameClient.ClientTrace"/> (battle out, move learn).</summary>
        private static readonly SolidColorBrush PboClientTraceBrush =
            new SolidColorBrush(Color.FromRgb(0x6B, 0x85, 0x97));

        public MainWindow()
        {
#if !DEBUG
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
#endif
            /*{
                ServicePointManager.Expect100Continue = true;
                ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
            }*/

            Thread.CurrentThread.Name = "UI Thread";
            Bot = new BotClient();
            Bot.ConnectionOpened += Bot_ConnectionOpened;
            Bot.ConnectionClosed += Bot_ConnectionClosed;
            //Bot.WebSuccessfullyLoggedIn += OnWebSuccessfullyLoggedIn;
            Bot.AutoReconnector.StateChanged += Bot_AutoReconnectorStateChanged;
            Bot.PokemonEvolver.StateChanged += Bot_PokemonEvolverStateChanged;
            Bot.LogMessage += Bot_LogMessage;
            Bot.ColoredLogMessage += Bot_ColoredLogMessage;
            Bot.ClientChanged += Bot_ClientChanged;
            Bot.StateChanged += Bot_StateChanged;

            InitializeComponent();

            Bot.PokemonEvolver.IsEnabled = Bot.Settings.AutoEvolve;
            // Keep auto-reconnect ON by default on every startup.
            if (!Bot.Settings.AutoReconnect)
                Bot.Settings.AutoReconnect = true;
            Bot.AutoReconnector.IsEnabled = true;

            FileLog = new FileLogger();

            _refreshPlayers = DateTime.UtcNow;
            _refreshPlayersDelay = 5000;

            Team = new TeamView(Bot, this);
            MapDebug = new MapDebugView(Bot);
            MapInteract = new MapInteractView(Bot);
            DebugLog = new DebugLogView(Bot);
            ChatCommandsView = new ChatCommandsView(Bot);
            Inventory = new InventoryView(Bot, this);
            BattleStat = new BattleStatView(this);
            MoveLearn = new MoveLearnView(Bot);
            MoveForget = new MoveForgetView(Bot);
            BattleConfigure = new BattleConfigureView(Bot);
            Players = new PlayersView(Bot, this);


            AddView(Team, TeamContent, TeamTab, true);
            AddView(MapDebug, MapContent, MapTab);
            AddView(MapInteract, MapViewContent, MapViewTab);
            AddView(DebugLog, DebugLogContent, DebugLogTab);
            AddView(ChatCommandsView, ChatCommandsContent, ChatTab);
            AddView(Inventory, InventoryContent, InventoryTab);
            AddView(BattleStat, BattleStatsContent, BattleStatTab);
            AddView(MoveLearn, MoveLearnContent, MoveLearnTab);
            AddView(MoveForget, MoveForgetContent, MoveForgetTab);
            AddView(BattleConfigure, BattleConfigureContent, BattleConfigureTab);
            AddView(Players, PlayersContent, PlayersTab);
            UpdateEnableDebugTabsButtonLabel();
            ApplyDebugTabsVisibility(Bot.Settings.EnableDebugTabs);

            App.InitializeVersion();

            SetTitle(null);
            LogMessage("Running " + App.Name + " by " + App.Author + ", version " + App.Version);
            if (App.IsBeta)
            {
                LogMessage("This is a BETA version. Bugs, crashes and bans might occur.");
                LogMessage("Join the Discord chat for the latest information and to report issues.");
            }

            LogMessage("Server: Pokemon Battle Online — TCP gameserver-pbo.com:8000 (protobuf).");

            if (!string.IsNullOrEmpty(Bot.Settings.LastScript) && File.Exists(Bot.Settings.LastScript))
            {
                LogMessage($"Reloadable Script: {Bot.Settings.LastScript}.\tPress Ctrl+R to reload.");
                ReloadPopup.IsEnabled = true;
                ReloadPopup.Content = "Reload " + Path.GetFileName(Bot.Settings.LastScript) + "\tCtrl+R";
            }
            else
            {
                ReloadPopup.IsEnabled = false;
                ReloadPopup.Content = "Reload Script";
                Bot.Settings.LastScript.Clear(); //lol
            }

            _ = Task.Run(UpdateClientsLoopAsync);
            Dispatcher.BeginInvoke(new Action(TryAutoLoginFromStartupArgs), System.Windows.Threading.DispatcherPriority.Background);
        }

        private void TryAutoLoginFromStartupArgs()
        {
            string key = App.AutoLoginAccountKey;
            if (string.IsNullOrWhiteSpace(key))
                return;

            try
            {
                lock (Bot)
                {
                    // Already connected/connecting: skip.
                    bool ppoConnected = Bot.Game != null && Bot.Game.IsConnected;
                    bool pboSessionActive = Bot.PboGame != null;
                    if (ppoConnected || pboSessionActive)
                        return;

                    Account account = null;
                    if (Bot.AccountManager.Accounts.TryGetValue(key, out var byFile))
                    {
                        account = byFile;
                    }
                    else
                    {
                        account = Bot.AccountManager.Accounts.Values.FirstOrDefault(a =>
                            string.Equals(a?.Name, key, StringComparison.OrdinalIgnoreCase));
                    }
                    if (account == null || string.IsNullOrWhiteSpace(account.Password))
                        account = TryLoadAccountFromJsonFallback(key);
                    if (account == null || string.IsNullOrWhiteSpace(account.Name) || string.IsNullOrWhiteSpace(account.Password))
                    {
                        LogMessage("[AutoLogin] Account not found or missing password: " + key, Brushes.OrangeRed);
                        return;
                    }

                    LoginButton.IsEnabled = false;
                    LoginButton2.Content = "Logout";
                    LoginButton2.IsEnabled = false;
                    LogMessage("[AutoLogin] Connecting with account '" + account.Name + "'...");
                    Bot.Login(new Account(account.Name)
                    {
                        Password = account.Password,
                        ID = account.ID,
                        Socks = account.Socks,
                        HttpProxy = account.HttpProxy
                    }, false);
                }
            }
            catch (Exception ex)
            {
                LoginButton.IsEnabled = true;
                LoginButton2.Content = "Login";
                LoginButton2.IsEnabled = true;
                Msg("AutoLogin Error", "", ex);
            }
        }

        private static Account TryLoadAccountFromJsonFallback(string key)
        {
            try
            {
                string trimmedKey = (key ?? "").Trim().Trim('"');
                if (trimmedKey.Length == 0)
                    return null;

                string baseDir = AppDomain.CurrentDomain.BaseDirectory ?? ".";
                string cwd = Environment.CurrentDirectory ?? ".";
                string asmDir = Path.GetDirectoryName(typeof(MainWindow).Assembly.Location) ?? baseDir;

                var candidateDirs = new List<string>
                {
                    Path.Combine(baseDir, "Account"),
                    Path.Combine(cwd, "Account"),
                    Path.Combine(asmDir, "Account")
                };

                // If running from bin\Debug while accounts are in bin\Debug2 (or vice versa), probe sibling output folders.
                string parent = Directory.GetParent(baseDir)?.FullName;
                if (!string.IsNullOrWhiteSpace(parent))
                {
                    candidateDirs.Add(Path.Combine(parent, "Debug2", "Account"));
                    candidateDirs.Add(Path.Combine(parent, "Debug", "Account"));
                    candidateDirs.Add(Path.Combine(parent, "Release", "Account"));
                }

                // De-duplicate dirs (case-insensitive on Windows).
                var dedup = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var dirs = new List<string>();
                foreach (var d in candidateDirs)
                {
                    if (string.IsNullOrWhiteSpace(d)) continue;
                    if (dedup.Add(d))
                        dirs.Add(d);
                }

                // 1) direct file key: Account\<key>.json in any candidate dir
                for (int i = 0; i < dirs.Count; i++)
                {
                    string accountDir = dirs[i];
                    if (!Directory.Exists(accountDir)) continue;
                    var mgr = new AccountManager(accountDir);
                    if (mgr.Accounts.TryGetValue(trimmedKey, out var a) && a != null)
                        return a;
                }

                // 2) fallback by "name" inside json in any candidate dir
                for (int i = 0; i < dirs.Count; i++)
                {
                    string accountDir = dirs[i];
                    if (!Directory.Exists(accountDir)) continue;
                    var mgr = new AccountManager(accountDir);
                    var byName = mgr.Accounts.Values.FirstOrDefault(a =>
                        string.Equals(a?.Name, trimmedKey, StringComparison.OrdinalIgnoreCase));
                    if (byName != null)
                        return byName;
                }
            }
            catch
            {
                // best-effort fallback
            }
            return null;
        }

        private void Bot_ConnectionOpened()
        {
            Dispatcher.InvokeAsync(delegate
            {
                SetTitle(Bot.Account.Name);
                LoginButton.IsEnabled = true;
                LoginButton2.Content = "Logout";
                LoginButton2.IsEnabled = true;
                LoginButtonIcon.Kind = PackIconKind.Logout;
                LogMessage("Connected to the game server.", (Brush)new BrushConverter().ConvertFrom("#28d659"));
                LogMessage("Sending authentication to the server....", Brushes.ForestGreen);
            });
        }

        private void Bot_ConnectionClosed()
        {
            Dispatcher.InvokeAsync(delegate
            {
                SetTitle(null);
                LoginButton.IsEnabled = true;
                LoginButton2.Content = "Login";
                LoginButton2.IsEnabled = true;
                LoginButtonIcon.Kind = PackIconKind.Login;
                StatusText.Text = "Offline";
                StatusText.Foreground = Brushes.Red;
            });
        }

        /*private void Bot_LoggingFailed(Exception ex)
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage(@"Logging failed. Please check your password and username again or please use another Http proxy (if you have used one).", Brushes.OrangeRed);
                LoginButton.IsEnabled = true;
                LoginButton2.Content = "Login";
                LoginButton2.IsEnabled = true;
                LoginButtonIcon.Kind = PackIconKind.Login;
                StatusText.Text = "Offline";
                StatusText.Foreground = Brushes.Red;
            });
        }*/

        private void Client_LoggedIn()
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("Loaded Game Data successfully!", (Brush)new BrushConverter().ConvertFrom("#28d659"));
                StatusText.Text = "Online";
                StatusText.Foreground = (Brush)new BrushConverter().ConvertFrom("#28d659");
            });
        }

        private void Bot_ColoredLogMessage(string message, uint argb)
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage(message, new SolidColorBrush(Color.FromArgb(
                    (byte)((argb & 0xff000000) >> 24),
                    (byte)((argb & 0x00ff0000) >> 16),
                    (byte)((argb & 0x0000ff00) >> 8),
                    (byte)(argb & 0x000000ff))) as Brush);
            });
        }

        private void SetTitle(string username)
        {
            Title = username == null ? "" : username + " - ";
            Title += App.Name + " " + App.Version;
#if DEBUG
            Title += " (debug)";
#endif
            MainTitle.Text = Title;
        }

        private void TaskScheduler_UnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            Dispatcher.InvokeAsync(() => HandleUnhandledException(e.Exception.InnerException));
        }

        private void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            HandleUnhandledException(e.ExceptionObject as Exception);
        }

        private void HandleUnhandledException(Exception ex)
        {
            try
            {
                if (ex != null)
                {
                    File.WriteAllText("crash_" + DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss") + ".txt",
                        App.Name + @" " + App.Version + @" crash report: " + Environment.NewLine + ex);
                }
                MessageBox.Show(App.Name + " encountered a fatal error. The application will now terminate." + Environment.NewLine +
                    "An error file has been created next to the application.", App.Name + " - Fatal error", MessageBoxButton.OK, MessageBoxImage.Error);
                Environment.Exit(0);
            }
            catch
            {
                //ignore
            }
        }

        private async Task UpdateClientsLoopAsync()
        {
            while (true)
            {
                PPOProtocol.GameClient ppoGame = null;
                lock (Bot)
                {
                    ppoGame = Bot.Game;
                }

                // Keep PPO polling on the same worker loop, but do not hold Bot lock while
                // calling Bot.Update(): login connect can block for network timeout and freeze UI
                // handlers that also lock(Bot) (Login button, toggles, etc).
                ppoGame?.Update();
                Bot.Update();

                await Task.Delay(15).ConfigureAwait(false);
            }
        }

        public void LogMessage(string message, Brush color)
        {
            /*var test = new TextRange(MessageTextBox.Document.ContentEnd, MessageTextBox.Document.ContentEnd)
            {
                Text = "[" + DateTime.Now.ToLongTimeString() + "] " + message + '\r'
            };

            // Coloring there.
            test.ApplyPropertyValue(TextElement.ForegroundProperty, color);*/
            var text = "[" + DateTime.Now.ToLongTimeString() + "] " + message;
            AppendLineToRichTextBox(MessageTextBox, text, color);
            FileLog.Append(text);
            //MessageTextBox.ScrollToEnd();
        }

        public static void AppendLineToRichTextBox(RichTextBox richTextBox, string message, Brush color = null)
        {
            if (color is null)
                color = Brushes.Aqua;

            Paragraph para;

            para = richTextBox.Document.Blocks.LastBlock as Paragraph;

            para.Inlines.Add(new Run(message)
            {
                Foreground = color
            });

            richTextBox.Document.Blocks.Add(para);
            // adding extra line...
            richTextBox.Document.Blocks.Add(new Paragraph() { Margin = new Thickness(0) });

            var range = new TextRange(richTextBox.Document.ContentStart, richTextBox.Document.ContentEnd);
            if (range.Text.Length > 12000)
            {
                var text = range.Text;
                text = text.Substring(text.Length - 10000, 10000);
                var index = text.IndexOf(Environment.NewLine, StringComparison.Ordinal);
                if (index != -1)
                {
                    text = text.Substring(index + Environment.NewLine.Length);
                }
                var remove_lines = richTextBox.Document.Blocks.Count - (int)text.TotalLines();
                for (var i = remove_lines; i >= 0; i--)
                {
                    richTextBox.Document.Blocks.Remove(richTextBox.Document.Blocks.ElementAt(i));
                }
            }

            if (richTextBox.Selection.IsEmpty)
            {
                richTextBox.CaretPosition = richTextBox.Document.ContentEnd;
                richTextBox.ScrollToEnd();
            }
        }

        private void LogMessage(string message)
        {
            var bc = new BrushConverter();
            LogMessage(message, (Brush)bc.ConvertFrom("#FF99AAB5"));
        }

        private void LogMessage(string format, params object[] args)
        {
            LogMessage(string.Format(format, args));
        }

        private void AutoEvolveSwitch_Checked(object sender, RoutedEventArgs e)
        {
            lock (Bot)
            {
                Bot.PokemonEvolver.IsEnabled = true;
            }
        }

        private void AutoEvolveSwitch_Unchecked(object sender, RoutedEventArgs e)
        {
            lock (Bot)
            {
                Bot.PokemonEvolver.IsEnabled = false;
            }
        }

        private void Bot_PokemonEvolverStateChanged(bool value)
        {
            Dispatcher.InvokeAsync(delegate
            {
                Bot.Settings.AutoEvolve = value;
                if (AutoEvolveSwitch.IsChecked == value) return;
                AutoEvolveSwitch.IsChecked = value;
            });
        }

        private void AutoReconnectSwitch_Checked(object sender, RoutedEventArgs e)
        {
            lock (Bot)
            {
                Bot.AutoReconnector.IsEnabled = true;
            }
        }

        private void AutoReconnectSwitch_Unchecked(object sender, RoutedEventArgs e)
        {
            lock (Bot)
            {
                Bot.AutoReconnector.IsEnabled = false;

            }
        }

        private void Bot_AutoReconnectorStateChanged(bool value)
        {
            Dispatcher.InvokeAsync(delegate
            {
                Bot.Settings.AutoReconnect = value;
                if (AutoReconnectSwitch.IsChecked == value) return;
                AutoReconnectSwitch.IsChecked = value;
            });
        }

        private void OpenLoginWindow()
        {
            var login = new LoginWindow(Bot) { Owner = this };
            var result = login.ShowDialog();
            if (result != true)
            {
                return;
            }
            LoginButton.IsEnabled = false;
            LoginButton2.Content = "Logout";
            LoginButton2.IsEnabled = false;
            Login(login);
        }
        /// <summary>
        /// Login to the server manually.
        /// </summary>
        /// <param name="login"></param>
        private void Login(LoginWindow login)
        {
            try
            {
                if (login.IsRegisterMode)
                {
                    var req = new PboRegisterAccountRequest(login.Username, login.Password, login.Email);
                    if (!req.IsValid)
                    {
                        MessageBox.Show("Username, password, and a non-empty email are required to register.", App.Name, MessageBoxButton.OK, MessageBoxImage.Information);
                        LoginButton.IsEnabled = true;
                        LoginButton2.Content = "Login";
                        LoginButton2.IsEnabled = true;
                        return;
                    }
                    if (!login.TryBuildSocks5ConnectAndPersist(out PboSocks5Settings socks5, out Socks socksPersist, out string proxyErr))
                    {
                        MessageBox.Show(proxyErr ?? "Invalid proxy settings.", App.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
                        LoginButton.IsEnabled = true;
                        LoginButton2.Content = "Login";
                        LoginButton2.IsEnabled = true;
                        return;
                    }
                    LogMessage("Registering new account on PBO (Reg_Mes)…", (Brush)new BrushConverter().ConvertFrom("#28d659"));
                    Bot.BeginRegisterAccount(req, socks5, socksPersist);
                    return;
                }

                lock (Bot)
                {
                    var account = new Account(login.Username) { Password = login.Password };

                    // Match AutoLogin: merge saved account so SOCKS/HTTP proxy from Account\*.json are not dropped.
                    // Dictionary key is the JSON file stem; Name inside JSON may differ — try both.
                    Account saved = null;
                    if (!Bot.AccountManager.Accounts.TryGetValue(login.Username, out saved))
                    {
                        saved = Bot.AccountManager.Accounts.Values.FirstOrDefault(a =>
                            string.Equals(a?.Name, login.Username, StringComparison.OrdinalIgnoreCase));
                    }
                    if (saved != null)
                    {
                        account.Password = saved.Password;
                        account.ID = saved.ID;
                        if (saved.Socks != null)
                        {
                            account.Socks.Version = saved.Socks.Version;
                            account.Socks.Host = saved.Socks.Host;
                            account.Socks.Port = saved.Socks.Port;
                            account.Socks.Username = saved.Socks.Username;
                            account.Socks.Password = saved.Socks.Password;
                        }
                        if (saved.HttpProxy != null)
                        {
                            account.HttpProxy.Host = saved.HttpProxy.Host;
                            account.HttpProxy.Port = saved.HttpProxy.Port;
                        }
                    }

                    /*if (string.IsNullOrEmpty(account.ID) || string.IsNullOrEmpty(account.HashPassword) || string.IsNullOrEmpty(account.Username))
                        LogMessage("Connecting and logging in to the web server....", (Brush)new BrushConverter().ConvertFrom("#28d659"));
                    else
                        LogMessage("Connecting to the server....", (Brush)new BrushConverter().ConvertFrom("#28d659"));

                    if (login.HasProxy && login.ProxyPort > 0)
                    {
                        account.Socks.Version = (SocksVersion)login.ProxyVersion;
                        account.Socks.Host = login.ProxyHost;
                        account.Socks.Port = login.ProxyPort;
                        account.Socks.Username = login.ProxyUsername;
                        account.Socks.Password = login.ProxyPassword;
                    }
                    if (login.HasHttpProxy && login.HttpProxyPort > 0)
                    {
                        account.HttpProxy.Host = login.HttpProxyHost;
                        account.HttpProxy.Port = login.HttpProxyPort;
                    }*/
                    LogMessage("Connecting to the server....", (Brush)new BrushConverter().ConvertFrom("#28d659"));
                    Bot.Login(account, login.SaveIdAndHashPassword);
                }
            }
            catch (Exception e)
            {
                LoginButton.IsEnabled = true;
                LoginButton2.Content = "Login";
                LoginButton2.IsEnabled = true;
                Msg("Error", "", e);
            }
        }

        private void Bot_StateChanged(BotClient.State state)
        {
            Dispatcher.InvokeAsync(delegate
            {
                string stateText;
                if (state == BotClient.State.Started)
                {
                    stateText = "started";
                    StartScriptButtonIcon.Kind = PackIconKind.Pause;
                }
                else if (state == BotClient.State.Paused)
                {
                    stateText = "paused";
                    StartScriptButtonIcon.Kind = PackIconKind.Play;
                }
                else
                {
                    stateText = "stopped";
                    StartScriptButtonIcon.Kind = PackIconKind.Play;
                }
                if (stateText == "started")
                { LogMessage("Bot " + stateText, (Brush)new BrushConverter().ConvertFrom("#28d659")); }
                else
                { LogMessage("Bot " + stateText, Brushes.OrangeRed); }
            });
        }

        private void Bot_LogMessage(string message)
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage(message);
            });
        }

        private void LoginButton_Click(object sender, RoutedEventArgs e)
        {
            bool shouldLogin = false;
            lock (Bot)
            {
                // PPO connected to game server, or any PBO TCP session (including logged-in or still connecting).
                bool ppoConnected = Bot.Game != null && Bot.Game.IsConnected;
                bool pboSessionActive = Bot.PboGame != null;
                if (!ppoConnected && !pboSessionActive)
                    shouldLogin = true;
                else
                    Logout();
            }
            if (shouldLogin)
            {
                OpenLoginWindow();
            }
        }

        private void Logout()
        {
            LogMessage("Logging out...", Brushes.OrangeRed);
            lock (Bot)
            {
                Bot.LogoutApi(false);
            }
        }

        private void AddView(UserControl view, ContentControl content, ListViewItem button, bool visible = false)
        {
            _views.Add(new TabView
            {
                Content = content,
                Button = button
            });
            content.Content = view;
            if (visible)
            {
                content.Visibility = Visibility.Visible;
            }
            else
            {
                content.Visibility = Visibility.Collapsed;
            }
            button.Selected += ViewButton_Click;
        }

        private void ViewButton_Click(object sender, RoutedEventArgs e)
        {
            SelectSidebarTab(sender as ListViewItem);
        }

        private void SelectSidebarTab(ListViewItem selectedButton)
        {
            if (selectedButton == null)
                return;
            foreach (var view in _views)
            {
                if (Equals(view.Button, selectedButton))
                {
                    view.Content.Visibility = Visibility.Visible;
                    _refreshPlayersDelay = Equals(view.Content, PlayersContent) ? 200 : 5000;
                }
                else
                {
                    view.Content.Visibility = Visibility.Collapsed;
                }
            }
            if (MoveLearnContent.Visibility == Visibility.Visible)
                MoveLearn?.SyncAllowListToLiveGameClient();
        }

        private void ApplyDebugTabsVisibility(bool show)
        {
            var visibility = show ? Visibility.Visible : Visibility.Collapsed;
            MapTab.Visibility = visibility;
            DebugLogTab.Visibility = visibility;
            ChatTab.Visibility = visibility;
            PlayersTab.Visibility = visibility;
            BattleStatTab.Visibility = visibility;

            if (!show)
            {
                if (SidebarTabsListView.SelectedItem == MapTab
                    || SidebarTabsListView.SelectedItem == DebugLogTab
                    || SidebarTabsListView.SelectedItem == ChatTab
                    || SidebarTabsListView.SelectedItem == PlayersTab
                    || SidebarTabsListView.SelectedItem == BattleStatTab)
                {
                    TeamTab.IsSelected = true;
                    SelectSidebarTab(TeamTab);
                }

                MapContent.Visibility = Visibility.Collapsed;
                DebugLogContent.Visibility = Visibility.Collapsed;
                ChatCommandsContent.Visibility = Visibility.Collapsed;
                PlayersContent.Visibility = Visibility.Collapsed;
                BattleStatsContent.Visibility = Visibility.Collapsed;
            }
        }

        private void UpdateEnableDebugTabsButtonLabel()
        {
            if (EnableDebugTabsButtonCaption != null)
            {
                EnableDebugTabsButtonCaption.Text = Bot.Settings.EnableDebugTabs ? "On" : "Off";
            }
        }

        private void EnableDebugTabsButton_OnClick(object sender, RoutedEventArgs e)
        {
            Bot.Settings.EnableDebugTabs = !Bot.Settings.EnableDebugTabs;
            ApplyDebugTabsVisibility(Bot.Settings.EnableDebugTabs);
            UpdateEnableDebugTabsButtonLabel();
        }

        private void BuyGamePassMartItemButton_OnClick(object sender, RoutedEventArgs e)
        {
            LogMessage("Quick-buy shortcut is restored in UI; wire action is not mapped in this build yet.");
        }

        private void UseGamePassItemButton_OnClick(object sender, RoutedEventArgs e)
        {
            LogMessage("Use donator pack shortcut is restored in UI; wire action is not mapped in this build yet.");
        }

        private void BuyMartPokeBalls10Button_OnClick(object sender, RoutedEventArgs e)
        {
            LogMessage("Buy x10 ball shortcut is restored in UI; wire action is not mapped in this build yet.");
        }

        private void Bot_ClientChanged()
        {
            lock (Bot)
            {
                if (Bot.Game != null)
                {
                    Bot.Game.LoggedIn += Client_LoggedIn;
                    //Bot.Game.LoggingError += Bot_LoggingFailed;
                    Bot.Game.PlayerDataUpdated += Game_PlayerDataUpdated;
                    Bot.Game.InventoryUpdated += Client_InventoryUpdated;
                    Bot.Game.MapUpdated += Game_MapUpdated;
                    Bot.Game.TeamUpdated += Client_PokemonsUpdated;
                    Bot.Game.BattleStarted += Client_BattleStarted;
                    Bot.Game.BattleEnded += Client_BattleEnded;
                    Bot.Game.PlayerPositionUpdated += Game_PlayerPositionUpdated;
                    Bot.Game.BattleMessage += Client_BattleMessage;
                    Bot.Game.EnemyUpdated += Battle_EnemyUpdated;
                    Bot.Game.SuccessfullyAuthenticated += Client_SuccessfullyAuthenticated;
                    Bot.Game.AuthenticationFailed += Client_AuthenticationFailed;
                    Bot.Game.ChatMessage += ChatCommandsView.ChatMessage_Receieved;
                    Bot.Game.PrivateChat += ChatCommandsView.ProcessPrivateMessages;
                    Bot.Game.ShopOpened += Client_ShopOpened;
                    Bot.Game.SystemMessage += Client_SystemMessage;
                    Bot.Game.PlayerAdded += Client_PlayerAdded;
                    Bot.Game.PlayerUpdated += Client_PlayerUpdated;
                    Bot.Game.PlayerRemoved += Client_PlayerRemoved;
                }
                if (_pboUiHook != null)
                {
                    _pboUiHook.MapSwitched -= Client_PboMapSwitched;
                    _pboUiHook.PlayerMoved -= Client_PboPlayerMoved;
                    _pboUiHook.PlayerStateUpdated -= Client_PboPlayerStateUpdated;
                    _pboUiHook.BattleStarted -= Client_PboBattleStarted;
                    _pboUiHook.BattleWon -= Client_PboBattleWon;
                    _pboUiHook.BattleLost -= Client_PboBattleLost;
                    _pboUiHook.BattleTied -= Client_PboBattleTied;
                    _pboUiHook.BattleForceEnded -= Client_PboBattleForceEnded;
                    _pboUiHook.HealTeamReceived -= Client_PboHealTeam;
                    _pboUiHook.ExtendedSyncMovement -= Client_PboExtendedSyncMovement;
                    _pboUiHook.InventoryUpdated -= Client_PboInventoryUpdated;
                    _pboUiHook.ClientTrace -= Client_PboClientTrace;
                    _pboUiHook = null;
                }
                if (Bot.PboGame != null)
                {
                    _pboUiHook = Bot.PboGame;
                    Bot.PboGame.MapSwitched += Client_PboMapSwitched;
                    Bot.PboGame.PlayerMoved += Client_PboPlayerMoved;
                    Bot.PboGame.PlayerStateUpdated += Client_PboPlayerStateUpdated;
                    Bot.PboGame.BattleStarted += Client_PboBattleStarted;
                    Bot.PboGame.BattleWon += Client_PboBattleWon;
                    Bot.PboGame.BattleLost += Client_PboBattleLost;
                    Bot.PboGame.BattleTied += Client_PboBattleTied;
                    Bot.PboGame.BattleForceEnded += Client_PboBattleForceEnded;
                    Bot.PboGame.HealTeamReceived += Client_PboHealTeam;
                    Bot.PboGame.ExtendedSyncMovement += Client_PboExtendedSyncMovement;
                    Bot.PboGame.InventoryUpdated += Client_PboInventoryUpdated;
                    Bot.PboGame.ClientTrace += Client_PboClientTrace;
                    // Login may finish before this subscription runs; sync once if already logged in.
                    if (Bot.PboGame.IsLoggedIn)
                        Client_PboInventoryUpdated();
                }
            }
            Dispatcher.InvokeAsync(delegate
            {
                var acc = Bot.Account?.Name;
                if (Bot.Game != null || (Bot.PboGame != null && Bot.PboGame.IsLoggedIn))
                {
                    if (!string.IsNullOrEmpty(acc))
                        FileLog.OpenFile(acc);
                }
                else
                    FileLog.CloseFile();

                if (Bot.PboGame != null && Bot.PboGame.IsLoggedIn)
                {
                    StatusText.Text = "Online (PBO)";
                    StatusText.Foreground = (Brush)new BrushConverter().ConvertFrom("#28d659");
                    // After successful PBO login (including auto-reconnect), turn on map automation; sync move-learn from UI/store (allow-list defaults ON in settings v3).
                    MapInteract?.EnableAutomationIfPboLoggedIn();
                    MoveLearn?.SyncAllowListToLiveGameClient();
                    MoveForget?.ApplyCurrentToLiveClient();
                    BattleConfigure?.ApplyCurrentToLiveClient();
                }

                RefreshPboChrome();
            });
        }

        private void Client_PboPlayerStateUpdated()
        {
            Dispatcher.InvokeAsync(RefreshPboChrome);
        }

        private void Client_PboInventoryUpdated()
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    var pbo = Bot.PboGame;
                    if (pbo == null || !pbo.IsLoggedIn) return;

                    var inv = pbo.InventoryItems;
                    var list = new List<InventoryItem>(inv.Count);
                    for (int i = 0; i < inv.Count; i++)
                    {
                        var it = inv[i];
                        string name = PBOProtocol.PboItemCatalog.TryGetName(it.ItemId, out var n)
                            ? n
                            : ("Item#" + it.ItemId);
                        var row = new InventoryItem(name, it.Quantity, i) { PboItemId = it.ItemId };
                        list.Add(row);
                    }

                    Inventory.ItemsListView.ItemsSource = list;
                    Inventory.ItemsListView.Items.Refresh();
                    InventoryView.UpdateColumnWidths((GridView)Inventory.ItemsListView.View);
                }
            });
        }

        private void Client_PboBattleStarted(bool isWild)
        {
            Dispatcher.InvokeAsync(delegate
            {
                string msg;
                if (isWild)
                {
                    int dex = Bot.PboGame != null ? Bot.PboGame.CurrentWildDexId : 0;
                    int lvl = Bot.PboGame != null ? Bot.PboGame.CurrentWildLevel : 0;
                    bool shiny = Bot.PboGame != null && Bot.PboGame.LastWildBattleEnemyIsShiny;
                    bool alpha = Bot.PboGame != null && Bot.PboGame.LastWildBattleEnemyIsAlpha;
                    string wildName = PBOProtocol.GameClient.FormatPokedexSpeciesDisplayName(dex);
                    string marker = (shiny ? "★" : "") + (alpha ? "A" : "");
                    msg = "[Battle] Wild encounter — IsInBattle=true";
                    if (dex > 0 || lvl > 0 || shiny || alpha)
                    {
                        var pbo = Bot.PboGame;
                        int misc = pbo != null ? pbo.LastWildInitWildPokemonMiscStatusOrdinal : -1;
                        int sdForm = pbo != null ? pbo.LastWildOpponentShowdownFormIndex : -1;
                        string sdSpecies = pbo != null ? pbo.LastWildOpponentShowdownSpeciesKey : null;
                        string catchForm = pbo != null ? pbo.LastWildOpponentResolvedCatchFormName : null;
                        bool altCatchPred = pbo != null && pbo.IsWildShowdownAlternateFormOpponent();
                        msg += "  (opponent: " + wildName + (dex > 0 ? " / dex " + dex : "")
                               + (lvl > 0 ? " / lv " + lvl : "")
                               + (marker.Length > 0 ? " / mark " + marker : "")
                               + " / shiny=" + (shiny ? "true" : "false")
                               + " / alpha=" + (alpha ? "true" : "false")
                               + (misc >= 0 ? " / miscStatus=" + misc : "")
                               + (sdForm >= 0 ? " / sdForm=" + sdForm : "")
                               + (!string.IsNullOrEmpty(sdSpecies) ? " / sdSpecies=" + sdSpecies : "")
                               + (!string.IsNullOrEmpty(catchForm) ? " / catchForm=" + catchForm : "")
                               + " / altFormCatchPred=" + (altCatchPred ? "yes" : "no")
                               + ")";
                    }
                }
                else
                {
                    msg = "[Battle] Trainer battle — IsInBattle=true";
                }
                LogMessage(msg, Brushes.Aqua);
                StatusText.Text = "In Battle";
                StatusText.Foreground = Brushes.DodgerBlue;
            });
        }

        private void Client_PboBattleWon(bool wildBattleEnded)
        {
            Dispatcher.InvokeAsync(delegate
            {
                var pbo = Bot.PboGame;
                LogMessage("[Battle] Victory — IsInBattle=false" + (pbo != null && pbo.LastBattleMoneyReward > 0 ? "  (+" + pbo.LastBattleMoneyReward + "$)" : ""), Brushes.Aqua);
                if (wildBattleEnded && pbo != null)
                {
                    var catchDexList = MapBottingSettingsStore.ParseCatchWildDexIdsOrdered(
                        MapBottingSettingsStore.LoadOrDefaults().catchWildDexIdsCsv);
                    foreach (int dex in catchDexList)
                    {
                        pbo.TryGetSessionWildEncounterCount(dex, out int qty);
                        string species = PBOProtocol.PboPokedexCatalog.TryGetName(dex, out var nm) ? nm : "?";
                        LogMessage("[Session] total Id " + dex + " " + species + ": " + qty, Brushes.MediumPurple);
                    }
                    LogMessage("[Session] total shiny encountered: " + pbo.SessionWildShinyEncounterCount, Brushes.MediumPurple);
                    LogMessage("[Session] total alpha encountered: " + pbo.SessionWildAlphaEncounterCount, Brushes.MediumPurple);
                    LogMessage("[Session] total special form (Showdown e5-style species or formIndex>0): " + pbo.SessionWildSpecialFormEncounterCount, Brushes.MediumPurple);
                }
                RefreshPboBattleStatusFromPbo();
            });
        }

        private void Client_PboBattleLost()
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("[Battle] Defeat — IsInBattle=false", Brushes.Aqua);
                RefreshPboBattleStatusFromPbo();
            });
        }

        private void Client_PboBattleTied()
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("[Battle] Tie — IsInBattle=false", Brushes.Aqua);
                RefreshPboBattleStatusFromPbo();
            });
        }

        private void Client_PboBattleForceEnded()
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("[Battle] Battle ended (forced) — IsInBattle=false", Brushes.Aqua);
                RefreshPboBattleStatusFromPbo();
            });
        }

        private void Client_PboHealTeam()
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("[Heal] Team restored — HP & PP (Heal_Team_Mess 33).", Brushes.DodgerBlue);
            });
        }

        private void Client_PboClientTrace(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
#if !DEBUG
            // Release: skip verbose protocol / nurse-route diagnostics (full detail in Debug builds only).
            if (line.IndexOf("[DBG]", StringComparison.Ordinal) >= 0
                || line.IndexOf("[DIAG]", StringComparison.Ordinal) >= 0)
                return;
#endif
            // GameClient raises ClientTrace on the socket/read thread. Do not queue disk I/O + RichTextBox work as unbounded
            // Dispatcher.InvokeAsync items — long grinds stall the UI. File log on thread pool; UI at Background priority only.
            string trimmed = line.TrimEnd();
            string text = "[" + DateTime.Now.ToLongTimeString() + "] " + trimmed;
            bool levelUpSide = trimmed.IndexOf("[LevelUp]", StringComparison.Ordinal) >= 0
                || (trimmed.IndexOf("[MoveLearn]", StringComparison.Ordinal) >= 0
                    && trimmed.IndexOf("[DBG]", StringComparison.Ordinal) < 0);
            Task.Run(() =>
            {
                try
                {
                    if (levelUpSide && FileLogger.LevelUpSideFileLogEnabled)
                        FileLog.AppendLevelUp(text);
                    FileLog.Append(text);
                }
                catch
                {
                    // ignore
                }
            });
            var brush = PboClientTraceBrush;
            Dispatcher.BeginInvoke(new Action(() =>
            {
                try
                {
                    AppendLineToRichTextBox(MessageTextBox, text, brush);
                }
                catch
                {
                    // ignore
                }
            }), DispatcherPriority.Background);
        }

        private void Client_PboExtendedSyncMovement(string message)
        {
            Dispatcher.InvokeAsync(delegate { LogMessage(message, Brushes.DeepSkyBlue); });
        }

        /// <summary>Keeps status bar in sync with <see cref="PboGameClient.IsInBattle"/> (PBO does not use <see cref="BotClient.Game"/> battle events).</summary>
        private void RefreshPboBattleStatusFromPbo()
        {
            lock (Bot)
            {
                var pbo = Bot.PboGame;
                if (pbo == null || !pbo.IsLoggedIn) return;
                UpdatePboStatusBarForBattleFlag(pbo);
            }
        }

        private void UpdatePboStatusBarForBattleFlag(PboGameClient pbo)
        {
            if (pbo.IsInBattle)
            {
                StatusText.Text = "In Battle";
                StatusText.Foreground = Brushes.DodgerBlue;
            }
            else
            {
                StatusText.Text = "Online (PBO)";
                StatusText.Foreground = (Brush)new BrushConverter().ConvertFrom("#28d659");
            }
        }

        private void RefreshPboChrome()
        {
            lock (Bot)
            {
                var pbo = Bot.PboGame;
                if (pbo == null || !pbo.IsLoggedIn)
                {
                    Team?.RefreshPboParty();
                    return;
                }

                MoneyText.Text = pbo.Money + "$";
                MoneyTooltip.Text = "Money (PBO): " + pbo.Money + "$";
                Money1Tooltip.Text = MoneyTooltip.Text;
                Team?.RefreshPboParty();
                UpdatePboStatusBarForBattleFlag(pbo);
                PlayerPositionText.Text = "(" + pbo.GetPlayerTileX() + ", " + pbo.GetPlayerTileY() + ")";
            }
        }

        private void Client_PboMapSwitched(int mapId, int posX, int posY)
        {
            Dispatcher.InvokeAsync(delegate
            {
                PboGameClient g;
                lock (Bot) { g = Bot.PboGame; }
                MapNameText.Text = "Map " + mapId;
                if (g != null)
                    PlayerPositionText.Text = "(" + g.GetPlayerTileX() + ", " + g.GetPlayerTileY() + ")";
                else
                    PlayerPositionText.Text = "(" + posX + ", " + posY + ")";
            });
        }

        private void Client_PboPlayerMoved(int worldX, int worldY)
        {
            Dispatcher.InvokeAsync(delegate
            {
                PboGameClient g;
                lock (Bot) { g = Bot.PboGame; }
                if (g == null || !g.IsLoggedIn) return;
                PlayerPositionText.Text = "(" + g.GetPlayerTileX() + ", " + g.GetPlayerTileY() + ")";
            });
        }

        private void Client_SystemMessage(string message)
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage($"[System] {message}", (Brush)new BrushConverter().ConvertFrom("#28d659"));
            });
        }

        private void Client_AuthenticationFailed(string reason)
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("Authentication failed: " + reason, Brushes.OrangeRed);
            });
        }

        private void Client_SuccessfullyAuthenticated()
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("Successfully authenticated.",
                    (Brush)new BrushConverter().ConvertFrom("#28d659"));
            });
        }

        /*private void OnWebSuccessfullyLoggedIn()
        {
            Dispatcher.InvokeAsync(delegate
            {
                LogMessage("Successfully connected and logged in to the web server.",
                    (Brush)new BrushConverter().ConvertFrom("#28d659"));
                LogMessage("Connecting to the game server....", (Brush)new BrushConverter().ConvertFrom("#28d659"));
            });
        }*/

        private void Client_InventoryUpdated()
        {
            Dispatcher.InvokeAsync(delegate
            {
                IList<InventoryItem> items;
                lock (Bot)
                {
                    items = Bot.Game.Items.ToArray();
                }
                Inventory.ItemsListView.ItemsSource = items;
                Inventory.ItemsListView.Items.Refresh();
                InventoryView.UpdateColumnWidths((GridView)Inventory.ItemsListView.View);
            });
        }

        private void Client_ShopOpened(Shop shop)
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (Bot.Game != null)
                    {
                        var content = new StringBuilder();
                        content.Append("Shop opened:");
                        foreach (var item in shop.ShopItems)
                        {
                            content.AppendLine();
                            content.Append(item.Name);
                            content.Append($" (${ item.Price })");
                        }

                        LogMessage(content.ToString(), Brushes.White);
                    }
                }
            });
        }

        private void Client_BattleStarted()
        {
            Dispatcher.InvokeAsync(delegate
            {
                StatusText.Text = "In Battle";
                StatusText.Foreground = Brushes.DodgerBlue;
            });
        }

        private void Client_BattleEnded(int battleStatus)
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (Bot.Game != null)
                    {
                        var hasWon = (battleStatus & 0b100) > 0;
                        var hasLost = (battleStatus & 0b010) > 0;
                        var hasEnded = (battleStatus & 0b001) > 0;
                        if (hasEnded)
                            LogMessage("The battle has ended.", Brushes.Aqua);
                        else if (hasLost)
                            LogMessage("You've lost the battle!", Brushes.Aqua);
                        else if (hasWon)
                            LogMessage("You've won the battle!", Brushes.Aqua);

                        StatusText.Text = "Online";
                        StatusText.Foreground = (Brush)new BrushConverter().ConvertFrom("#28d659");
                    }
                }
            });
        }

        private void Battle_EnemyUpdated(IList<WildPokemon> opponents, int selectedPokemon)
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (opponents is null || opponents.Count > 0 is false || Bot.Game is null) return;
                    BattleStat.EnemiesListView.ItemsSource = opponents;
                    BattleStat.EnemiesListView.Items.Refresh();
                    BattleStatView.UpdateColumnWidths((GridView)BattleStat.EnemiesListView.View);
                }
            });
        }

        private void Client_PlayerAdded(PlayerInfos player)
        {
            if (_refreshPlayers < DateTime.UtcNow)
            {
                Dispatcher.InvokeAsync(delegate
                {
                    Players.RefreshView();
                });
                _refreshPlayers = DateTime.UtcNow.AddMilliseconds(_refreshPlayersDelay);
            }
        }

        private void Client_PlayerUpdated(PlayerInfos player)
        {
            if (_refreshPlayers < DateTime.UtcNow)
            {
                Dispatcher.InvokeAsync(delegate
                {
                    Players.RefreshView();
                });
                _refreshPlayers = DateTime.UtcNow.AddMilliseconds(_refreshPlayersDelay);
            }
        }

        private void Client_PlayerRemoved(PlayerInfos player)
        {
            if (_refreshPlayers < DateTime.UtcNow)
            {
                Dispatcher.InvokeAsync(delegate
                {
                    Players.RefreshView();
                });
                _refreshPlayers = DateTime.UtcNow.AddMilliseconds(_refreshPlayersDelay);
            }
        }

        private void Client_BattleMessage(string obj)
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (obj != "")
                        LogMessage(FirstCharToUpper(obj), Brushes.Aqua);
                }
            });
        }

        private void Client_PokemonsUpdated(bool isSorted)
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (Bot.Game != null)
                    {
                        if (isSorted)
                            Bot.Game.Team = Bot.Game.Team.OrderBy(pk => pk.Uid).ToList();
                        else
                        {
                            for (var i = 0; i < Bot.Game.Team.Count; i++)
                                Bot.Game.Team[i].Uid = i + 1;
                            Bot.Game.Team = Bot.Game.Team.OrderBy(p => p.Uid).ToList();
                        }
                    }
                    Team.RefreshUnifiedTeam();
                }
            });
        }

        private void Game_PlayerPositionUpdated()
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (Bot.Game != null && Bot.Game.IsMapLoaded)
                    {
                        MapNameText.Text = Bot.Game.MapName;
                        PlayerPositionText.Text = $@"({Bot.Game.PlayerX}, {Bot.Game.PlayerY})";
                    }
                }
            });
        }

        private void Game_MapUpdated()
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (Bot.Game != null && Bot.Game.IsMapLoaded)
                    {
                        MapNameText.Text = Bot.Game.MapName;
                        PlayerPositionText.Text = $@"({Bot.Game.PlayerX}, {Bot.Game.PlayerY})";
                    }
                }
            });
        }

        private void Game_PlayerDataUpdated()
        {
            Dispatcher.InvokeAsync(delegate
            {
                lock (Bot)
                {
                    if (Bot.Game != null)
                    {
#if DEBUG
                        System.Diagnostics.Debug.WriteLine($"[UI Money] PlayerDataUpdated -> display {Bot.Game.Money}$ (see GameClient [MoneySync] if this looks wrong after battle)");
#endif
                        MoneyText.Text = $@"{Bot.Game.Money}$";
                        CreditText.Text = $@"{Bot.Game.Credits}";
                        MoneyTooltip.Text = $@"Money: {Bot.Game.Money}$";
                        Money1Tooltip.Text = MoneyTooltip.Text;
                    }
                }
            });

        }

        /// <summary>Default Lua script shipped next to the exe (see PPORise.csproj copy). Walks parents for dev runs from VS.</summary>
        private static string ResolveDefaultBattleScriptPath()
        {
            string[] candidates =
            {
                Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "scripts", "battle_current_map.lua"),
                Path.Combine(Directory.GetCurrentDirectory(), "scripts", "battle_current_map.lua")
            };
            foreach (var p in candidates)
            {
                if (File.Exists(p))
                    return Path.GetFullPath(p);
            }
            var dir = new DirectoryInfo(AppDomain.CurrentDomain.BaseDirectory);
            for (var i = 0; i < 6 && dir != null; i++, dir = dir.Parent)
            {
                var p = Path.Combine(dir.FullName, "scripts", "battle_current_map.lua");
                if (File.Exists(p))
                    return Path.GetFullPath(p);
            }
            return null;
        }

        /// <summary>Load last script or bundled <c>battle_current_map.lua</c> so Start does not require a manual Load Script click.</summary>
        private void EnsureScriptLoadedBeforeStart()
        {
            if (Bot.Script != null)
                return;
            string path = null;
            if (!string.IsNullOrEmpty(Bot.Settings.LastScript) && File.Exists(Bot.Settings.LastScript))
                path = Bot.Settings.LastScript;
            else
                path = ResolveDefaultBattleScriptPath();
            if (path == null)
                return;
            LoadScript(path);
        }

        private void LoadScriptButton_OnClick(object sender, RoutedEventArgs e)
        {
            LoadScript();
        }

        private void LoadScript(string filePath = null)
        {
            if (filePath == null)
            {
                var openDialog = new OpenFileDialog
                {
                    Filter = App.Name + " Scripts|*.lua;*.txt|All Files|*.*"
                };
                var result = openDialog.ShowDialog();

                if (!(result.HasValue && result.Value))
                    return;

                filePath = openDialog.FileName;
            }

            try
            {
                Bot.Settings.LastScript = filePath;
                ReloadPopup.Content = "Reload " + Path.GetFileName(filePath) + "\tCtrl+R";
                ReloadPopup.IsEnabled = true;
                Bot.LoadScript(filePath);
                Dispatcher.InvokeAsync(() =>
                {
                    LogMessage("Script \"{0}\" by \"{1}\" successfully loaded", Bot.Script.Name, Bot.Script.Author);
                    if (Bot.Script != null)
                    {
                        Bot.Script.FlashBotWindow += FlashWindow;
                    }
                });
            }
            catch (Exception ex)
            {
                var filename = Path.GetFileName(filePath);
#if DEBUG
                LogMessage("Could not load script {0}: " + Environment.NewLine + "{1}", filename, ex);
#else
                LogMessage("Could not load script {0}: " + Environment.NewLine + "{1}", filename, ex.Message);
#endif
            }
        }

        private void FlashWindow()
        {
            var window = GetWindow(this);
            var handle = new WindowInteropHelper(window ?? throw new InvalidOperationException()).Handle;
            FlashWindowHelper.Flash(handle);
        }

        private void MainTitle_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ClickCount == 2)
                new AboutWindow { Owner = this }.ShowDialog();
        }

        private void StartButton_OnClick(object sender, RoutedEventArgs e)
        {
            lock (Bot)
            {
                if (Bot.Running == BotClient.State.Stopped)
                {
                    EnsureScriptLoadedBeforeStart();
                    Bot.Start();
                }
                else if (Bot.Running == BotClient.State.Started || Bot.Running == BotClient.State.Paused)
                {
                    Bot.Pause();
                }
            }
        }

        private void StopButton_OnClick(object sender, RoutedEventArgs e)
        {
            lock (Bot)
            {
                Bot.Stop();
            }
        }
        private static void Msg(string title = "", string message = "", Exception ex = null, MessageBoxImage icon = MessageBoxImage.None)
        {
            if (ex is null is false)
            {
                if (ex != null) MessageBox.Show(ex.Message, @"Error", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            else
            {
                MessageBox.Show(message, title, MessageBoxButton.OK, icon);
            }
        }

        private void ReloadHotKey_Executed(object sender, ExecutedRoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(Bot.Settings.LastScript))
            {
                LoadScript(Bot.Settings.LastScript);
            }
        }

        private void ReLoadScriptButton_OnClick(object sender, RoutedEventArgs e)
        {
            if (!string.IsNullOrEmpty(Bot.Settings.LastScript))
            {
                LoadScript(Bot.Settings.LastScript);
            }
        }

        private void ButtonOpenMenu_OnClick(object sender, RoutedEventArgs e)
        {
            ButtonCloseMenu.Visibility = Visibility.Visible;
            ButtonOpenMenu.Visibility = Visibility.Collapsed;
            LoginButton.Visibility = Visibility.Visible;
            PopupBox.Visibility = Visibility.Collapsed;
            LoadScriptButton.Visibility = Visibility.Visible;
            ReLoadScriptButton.Visibility = Visibility.Visible;
            StartButton.Visibility = Visibility.Visible;
            StopButton.Visibility = Visibility.Visible;
            MessageTextBox.CaretPosition = MessageTextBox.Document.ContentEnd;
            MessageTextBox.ScrollToEnd();
        }

        private void ButtonCloseMenu_OnClick(object sender, RoutedEventArgs e)
        {
            ButtonCloseMenu.Visibility = Visibility.Collapsed;
            ButtonOpenMenu.Visibility = Visibility.Visible;
            LoginButton.Visibility = Visibility.Collapsed;
            PopupBox.Visibility = Visibility.Visible;
            LoadScriptButton.Visibility = Visibility.Collapsed;
            ReLoadScriptButton.Visibility = Visibility.Collapsed;
            StartButton.Visibility = Visibility.Collapsed;
            StopButton.Visibility = Visibility.Collapsed;
            MessageTextBox.CaretPosition = MessageTextBox.Document.ContentEnd;
            MessageTextBox.ScrollToEnd();
        }

        private void MainWindow_OnDrop(object sender, DragEventArgs e)
        {
            if (e.Data.GetData(DataFormats.FileDrop) != null)
            {
                var file = (string[])e.Data.GetData(DataFormats.FileDrop);
                if (file != null)
                {
                    LoadScript(file[0]);
                }
            }
        }

        private void AboutButton_OnClick(object sender, RoutedEventArgs e)
        {
            new AboutWindow { Owner = this }.ShowDialog();
        }
    }
}