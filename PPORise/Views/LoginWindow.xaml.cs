using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using MaterialDesignThemes.Wpf;
using PBOProtocol;
using PPOBot;

namespace PPORise
{
    /// <summary>
    /// Interaction logic for LoginWindow.xaml
    /// </summary>
    public partial class LoginWindow : Window
    {
        #region CUSTOM EVENTS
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
        private void Window_Loaded(object sender, RoutedEventArgs e)
        {
            EnableBlur();
        }
        private void Window_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (e.ButtonState == MouseButtonState.Pressed && e.LeftButton == MouseButtonState.Pressed)
            {
                DragMove();
            }
        }
        #endregion
        private readonly BotClient _bot;
        public bool ShowAccounts { get; set; }
        /// <summary>True when user chose <b>Register</b> (vs Login).</summary>
        public bool IsRegisterMode { get; private set; }
        public string Username => UsernameTextBox.Text.Trim();
        public string Password => PasswordTextBox.Password;
        public string Email => EmailTextBox != null ? EmailTextBox.Text.Trim() : string.Empty;
        public bool HasProxy => ProxyCheckBox?.IsChecked != null && ProxyCheckBox.IsChecked.Value;
        //public bool HasHttpProxy => HttpProxyCheck?.IsChecked != null && HttpProxyCheck.IsChecked.Value;
        public bool SaveIdAndHashPassword => SaveIdHashCheckBox?.IsChecked != null && SaveIdHashCheckBox.IsChecked.Value;

        public int ProxyVersion
        {
            set
            {
                switch (value)
                {
                    case 4:
                        Socks4RadioButton.IsChecked = true;
                        break;
                    case 5:
                        Socks5RadioButton.IsChecked = true;
                        break;
                }
            }
            get => Socks4RadioButton.IsChecked != null && Socks4RadioButton.IsChecked.Value ? 4 : 5;
        }
        public string ProxyHost => ProxyHostTextBox.Text.Trim();

        public int ProxyPort { get; private set; } = -1;

        public string ProxyUsername => ProxyUsernameTextBox.Text.Trim();

        public string ProxyPassword => ProxyPasswordTextBox.Password;

        /*public string HttpProxyHost => HttpProxyHostTextBox.Text.Trim();

        public int HttpProxyPort { get; private set; } = -1;*/


        public LoginWindow(BotClient bot)
        {
            InitializeComponent();

            _bot = bot;
            IsRegisterMode = false;

            Title = App.Name + " - " + Title;
            UsernameTextBox.Focus();

            RefreshAccountList();
            RefreshVisibility();

            if (bot.AccountManager.Accounts.Count > 0)
                ShowAccounts_Click(null, null);
        }
        public void RefreshAccountList()
        {
            IEnumerable<Account> accountList;
            lock (_bot)
            {
                accountList = _bot.AccountManager.Accounts.Values.OrderBy(e => e.Name);
            }
            var accountListView = new List<string>();
            foreach (Account account in accountList)
            {
                accountListView.Add(account.FileName);
            }

            AccountListView.ItemsSource = accountListView;
            AccountListView.Items.Refresh();
        }
        private void LoginButton_Click(object sender, RoutedEventArgs e)
        {
            IsRegisterMode = false;
            if (Username.Length == 0)
            {
                UsernameTextBox.Focus();
                return;
            }
            if (Password.Length == 0)
            {
                PasswordTextBox.Focus();
                return;
            }

            /*if (HasProxy)
            {
                if (int.TryParse(ProxyPortTextBox.Text.Trim(), out int port) && port >= 0 && port <= 65535)
                {
                    ProxyPort = port;
                    goto CHECK_HTTP;
                }
            }
            CHECK_HTTP:
            if (HasHttpProxy)
            {
                if (int.TryParse(HttpProxyPortTextBox.Text.Trim(), out int httpport) && httpport >= 0 && httpport <= 65535)
                {
                    HttpProxyPort = httpport;
                }
            }*/

            DialogResult = true;
        }

        private void RegisterButton_Click(object sender, RoutedEventArgs e)
        {
            IsRegisterMode = true;
            if (Username.Length == 0)
            {
                UsernameTextBox.Focus();
                return;
            }
            if (Password.Length == 0)
            {
                PasswordTextBox.Focus();
                return;
            }
            if (string.IsNullOrWhiteSpace(Email))
            {
                EmailTextBox?.Focus();
                MessageBox.Show("Email is required to register a new account.", App.Name, MessageBoxButton.OK, MessageBoxImage.Information);
                return;
            }
            if (!TryBuildSocks5ConnectAndPersist(out _, out _, out string err))
            {
                MessageBox.Show(err ?? "Invalid proxy settings.", App.Name, MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            DialogResult = true;
        }

        /// <summary>Build SOCKS5 settings for PBO TCP when proxy is enabled; also a <see cref="Socks"/> copy to save on successful registration.</summary>
        public bool TryBuildSocks5ConnectAndPersist(out PboSocks5Settings connect, out Socks persist, out string errorMessage)
        {
            connect = null;
            persist = null;
            errorMessage = null;
            if (!HasProxy)
                return true;
            if (ProxyVersion == 4)
            {
                errorMessage = "SOCKS4 is not supported for PBO registration. Enable SOCKS5 or disable the proxy.";
                return false;
            }
            if (string.IsNullOrWhiteSpace(ProxyHost))
            {
                errorMessage = "Proxy host is required when \"Connect through a proxy server\" is checked.";
                return false;
            }
            if (!int.TryParse(ProxyPortTextBox.Text.Trim(), out int port) || port <= 0 || port > 65535)
            {
                errorMessage = "Proxy port must be a number between 1 and 65535.";
                return false;
            }
            bool anon = AnonymousCheckBox?.IsChecked == true;
            string u = anon ? null : (string.IsNullOrWhiteSpace(ProxyUsername) ? null : ProxyUsername);
            string p = anon ? null : (string.IsNullOrEmpty(ProxyPassword) ? null : ProxyPassword);
            connect = new PboSocks5Settings(ProxyHost.Trim(), port, u, p);
            persist = new Socks
            {
                Version = SocksVersion.Socks5,
                Host = ProxyHost.Trim(),
                Port = port,
                Username = u,
                Password = p
            };
            return true;
        }

        private void ProxyCheckBox_Checked(object sender, RoutedEventArgs e)
        {
            RefreshVisibility();
        }
        private void RefreshVisibility()
        {
            var hasProxy = ProxyCheckBox.IsChecked.Value ? Visibility.Visible : Visibility.Collapsed;
            var isSocks5 = ProxyCheckBox.IsChecked.Value && Socks5RadioButton.IsChecked.Value ? Visibility.Visible : Visibility.Collapsed;
            var hasAuth = ProxyCheckBox.IsChecked.Value && Socks5RadioButton.IsChecked.Value && !AnonymousCheckBox.IsChecked.Value ? Visibility.Visible : Visibility.Collapsed;
            //var hasHttp = HttpProxyCheck != null && HttpProxyCheck.IsChecked.Value ? Visibility.Visible : Visibility.Collapsed;

            if (ProxyTypePanel != null)
            {
                ProxyTypePanel.Visibility = hasProxy;
            }
            if (ProxyHostLabel != null)
            {
                ProxyHostLabel.Visibility = hasProxy;
            }
            if (ProxyHostTextBox != null)
            {
                ProxyHostTextBox.Visibility = hasProxy;
            }
            if (ProxyPortLabel != null)
            {
                ProxyPortLabel.Visibility = hasProxy;
            }
            if (ProxyPortTextBox != null)
            {
                ProxyPortTextBox.Visibility = hasProxy;
            }
            if (AnonymousCheckBox != null)
            {
                AnonymousCheckBox.Visibility = isSocks5;
            }
            if (ProxyUsernameLabel != null)
            {
                ProxyUsernameLabel.Visibility = hasAuth;
            }
            if (ProxyPasswordLabel != null)
            {
                ProxyPasswordLabel.Visibility = hasAuth;
            }
            if (ProxyUsernameTextBox != null)
            {
                ProxyUsernameTextBox.Visibility = hasAuth;
            }
            if (ProxyPasswordTextBox != null)
            {
                ProxyPasswordTextBox.Visibility = hasAuth;
            }
            /*if (HttpProxyHostLabel != null)
                HttpProxyHostLabel.Visibility = hasHttp;
            if (HttpProxyHostLabel != null)
                HttpProxyHostTextBox.Visibility = hasHttp;
            if (HttpProxyPortLabel != null)
                HttpProxyPortLabel.Visibility = hasHttp;
            if (HttpProxyPortTextBox != null)
                HttpProxyPortTextBox.Visibility = hasHttp;*/
        }
        private void ShowAccounts_Click(object sender, RoutedEventArgs e)
        {
            ShowAccounts = !ShowAccounts;
            if (ShowAccounts)
            {
                AccountList.Visibility = Visibility.Visible;
                AccountList.Width = 150;
                ArrowIcon.Kind = PackIconKind.ArrowLeft;
            }
            else
            {
                AccountList.Width = 0;
                AccountList.Visibility = Visibility.Hidden;
                ArrowIcon.Kind = PackIconKind.ArrowRight;
            }
        }
        private void AccountListView_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (AccountListView.SelectedItem == null)
            {
                return;
            }
            string accountName = AccountListView.SelectedItem.ToString();
            lock (_bot)
            {
                if (_bot.AccountManager.Accounts.ContainsKey(accountName))
                {
                    Account account = _bot.AccountManager.Accounts[accountName];
                    UsernameTextBox.Text = account.Name;
                    if (account.Password == null)
                    {
                        PasswordTextBox.Clear();
                    }
                    else
                    {
                        PasswordTextBox.Password = account.Password;
                    }
                    if (account.Socks.Version != SocksVersion.None || account.Socks.Username != null || account.Socks.Password != null
                        || account.Socks.Host != null || account.Socks.Port != -1)
                    {
                        ProxyCheckBox.IsChecked = true;
                    }
                    else
                    {
                        ProxyCheckBox.IsChecked = false;
                    }
                    if (account.Socks.Version == SocksVersion.Socks4)
                    {
                        ProxyVersion = 4;
                    }
                    else if (account.Socks.Version == SocksVersion.Socks5)
                    {
                        ProxyVersion = 5;
                    }
                    if (account.Socks.Host == null)
                    {
                        ProxyHostTextBox.Clear();
                    }
                    else
                    {
                        ProxyHostTextBox.Text = account.Socks.Host;
                    }
                    if (account.Socks.Port == -1)
                    {
                        ProxyPortTextBox.Clear();
                    }
                    else
                    {
                        ProxyPortTextBox.Text = account.Socks.Port.ToString();
                    }
                    if (account.Socks.Username != null || account.Socks.Password != null)
                    {
                        AnonymousCheckBox.IsChecked = false;
                    }
                    else
                    {
                        AnonymousCheckBox.IsChecked = true;
                    }
                    if (account.Socks.Username == null)
                    {
                        ProxyUsernameTextBox.Clear();
                    }
                    else
                    {
                        ProxyUsernameTextBox.Text = account.Socks.Username;
                    }
                    if (account.Socks.Password == null)
                    {
                        ProxyPasswordTextBox.Clear();
                    }
                    else
                    {
                        ProxyPasswordTextBox.Password = account.Socks.Password;
                    }

                    if (EmailTextBox != null)
                    {
                        if (string.IsNullOrEmpty(account.Email))
                            EmailTextBox.Clear();
                        else
                            EmailTextBox.Text = account.Email;
                    }

                    /*if (!string.IsNullOrEmpty(account.HttpProxy.Host) && account.HttpProxy.Port != -1)
                        HttpProxyCheck.IsChecked = true;
                    else
                        HttpProxyCheck.IsChecked = false;

                    if (!string.IsNullOrEmpty(account.HttpProxy.Host))
                        HttpProxyHostTextBox.Text = account.HttpProxy.Host;
                    else
                        HttpProxyHostTextBox.Clear();

                    if (account.HttpProxy.Port == -1)
                    {
                        HttpProxyPortTextBox.Clear();
                    }
                    else
                    {
                        HttpProxyPortTextBox.Text = account.HttpProxy.Port.ToString();
                    }*/
                }
            }
        }
        private void SaveAccountButton_Click(object sender, RoutedEventArgs e)
        {
            if (!ShowAccounts)
            {
                ShowAccounts_Click(null, null);
            }
            if (string.IsNullOrEmpty(UsernameTextBox.Text))
            {
                return;
            }
            
            var account = new Account(UsernameTextBox.Text.Trim());
            if (_bot.AccountManager.Accounts.ContainsKey(account.Name))
            {
                account.ID = _bot.AccountManager.Accounts[account.Name].ID;
                account.Password = _bot.AccountManager.Accounts[account.Name].Password;
            }

            if (!string.IsNullOrEmpty(PasswordTextBox.Password))
            {
                account.Password = PasswordTextBox.Password;
            }
            if (EmailTextBox != null)
                account.Email = string.IsNullOrWhiteSpace(EmailTextBox.Text) ? null : EmailTextBox.Text.Trim();

            if (HasProxy)
            {
                var socksVersion = SocksVersion.None;
                if (ProxyVersion == 4)
                {
                    socksVersion = SocksVersion.Socks4;
                }
                else if (ProxyVersion == 5)
                {
                    socksVersion = SocksVersion.Socks5;
                }
                account.Socks.Version = socksVersion;
                if (!string.IsNullOrEmpty(ProxyHostTextBox.Text))
                {
                    account.Socks.Host = ProxyHostTextBox.Text.Trim();
                }
                if (!string.IsNullOrEmpty(ProxyPortTextBox.Text))
                {
                    if (int.TryParse(ProxyPortTextBox.Text.Trim(), out int port))
                    {
                        account.Socks.Port = port;
                    }
                }
                if (!string.IsNullOrEmpty(ProxyUsernameTextBox.Text))
                {
                    account.Socks.Username = ProxyUsernameTextBox.Text.Trim();
                }
                if (!string.IsNullOrEmpty(ProxyPasswordTextBox.Password))
                {
                    account.Socks.Password = ProxyPasswordTextBox.Password;
                }
            }

            //if (HasHttpProxy)
            //{
            //    if (!string.IsNullOrEmpty(HttpProxyHostTextBox.Text))
            //    {
            //        account.HttpProxy.Host = HttpProxyHostTextBox.Text.Trim();
            //    }
            //    if (!string.IsNullOrEmpty(HttpProxyPortTextBox.Text))
            //    {
            //        if (int.TryParse(HttpProxyPortTextBox.Text.Trim(), out int httpport))
            //        {
            //            account.HttpProxy.Port = httpport;
            //        }
            //    }
            //}

            lock (_bot)
            {
                _bot.AccountManager.Accounts[account.Name] = account;
                _bot.AccountManager.SaveAccount(account.Name);
            }
            RefreshAccountList();
        }

        private void DeleteAccountButton_Click(object sender, RoutedEventArgs e)
        {
            if (AccountListView.SelectedItem == null)
            {
                return;
            }
            string name = AccountListView.SelectedItem.ToString();
            lock (_bot)
            {
                if (_bot.AccountManager.Accounts.ContainsKey(name))
                {
                    _bot.AccountManager.DeleteAccount(name);
                    RefreshAccountList();
                }
            }
        }

        private void GenerateUsernameButton_Click(object sender, RoutedEventArgs e)
        {
            UsernameTextBox.Text = LoginCredentialGenerator.MakeUsername();
            UsernameTextBox.Focus();
            UsernameTextBox.CaretIndex = UsernameTextBox.Text.Length;
        }

        private void GeneratePasswordButton_Click(object sender, RoutedEventArgs e)
        {
            PasswordTextBox.Password = LoginCredentialGenerator.MakePassword();
            PasswordTextBox.Focus();
        }

        private void GenerateEmailButton_Click(object sender, RoutedEventArgs e)
        {
            string basis = UsernameTextBox != null ? UsernameTextBox.Text.Trim() : string.Empty;
            EmailTextBox.Text = LoginCredentialGenerator.MakeEmail(basis);
            EmailTextBox.Focus();
            EmailTextBox.CaretIndex = EmailTextBox.Text.Length;
        }

        private void GenerateAllCredentialsButton_Click(object sender, RoutedEventArgs e)
        {
            UsernameTextBox.Text = LoginCredentialGenerator.MakeUsername();
            PasswordTextBox.Password = LoginCredentialGenerator.MakePassword();
            EmailTextBox.Text = LoginCredentialGenerator.MakeEmail(UsernameTextBox.Text.Trim());
            UsernameTextBox.Focus();
            UsernameTextBox.CaretIndex = UsernameTextBox.Text.Length;
        }

        /// <summary>Random credentials for login / registration; password uses crypto RNG (no dictionary words — PBO rejects those as WEAK_PASSWORD).</summary>
        private static class LoginCredentialGenerator
        {
            private static readonly string[] Adjectives =
            {
                "Quiet", "Swift", "Gentle", "Bold", "Bright", "Silver", "Golden", "Frost", "Solar", "Lunar",
                "Azure", "Crimson", "Jade", "Ivory", "Noble", "Brave", "Calm", "Wild", "Neon", "Ancient"
            };

            private static readonly string[] Nouns =
            {
                "River", "Comet", "Meadow", "Falcon", "Coral", "Pebble", "Harbor", "Summit", "Breeze", "Flame",
                "Shadow", "Beacon", "Canyon", "Glacier", "Orbit", "Cipher", "Atlas", "Nova", "Voyage", "Sparrow"
            };

            private static readonly string[] MailDomains =
            {
                "mailinator.com",
                "sharklasers.com"
            };

            private static Random CreateRng()
            {
                int seed = Environment.TickCount ^ Guid.NewGuid().GetHashCode();
                return new Random(seed);
            }

            private static string Pick(string[] items, Random rng)
            {
                return items[rng.Next(items.Length)];
            }

            public static string MakeUsername()
            {
                Random rng = CreateRng();
                string u = Pick(Adjectives, rng) + Pick(Nouns, rng) + rng.Next(10, 9999).ToString(CultureInfo.InvariantCulture);
                if (u.Length > 24)
                    u = u.Substring(0, 24);
                return u;
            }

            public static string MakePassword()
            {
                // PBO Reg_Fail id 4 = WEAK_PASSWORD: server still rejects passwords that contain scored English
                // substrings even with digits/symbols. Use high-entropy random (Base64 body + explicit punct tail).
                using (var rng = new RNGCryptoServiceProvider())
                {
                    byte[] secret = new byte[24];
                    rng.GetBytes(secret);
                    string b64 = Convert.ToBase64String(secret);
                    var sb = new StringBuilder(b64.Length + 4);
                    foreach (char ch in b64)
                    {
                        if (ch == '=') break;
                        if (ch == '+') sb.Append('x');
                        else if (ch == '/') sb.Append('Z');
                        else sb.Append(ch);
                    }
                    byte[] tail = new byte[2];
                    rng.GetBytes(tail);
                    char[] punct = { '!', '@', '#', '$', '%' };
                    sb.Append(punct[tail[0] % punct.Length]);
                    sb.Append((char)('0' + (tail[1] % 10)));
                    return sb.ToString();
                }
            }

            public static string MakeEmail(string usernameBasis)
            {
                Random rng = CreateRng();
                string local = SanitizeEmailLocal(usernameBasis);
                if (local.Length < 4)
                {
                    local = Pick(Adjectives, rng).ToLowerInvariant() + Pick(Nouns, rng).ToLowerInvariant()
                            + rng.Next(10, 99).ToString(CultureInfo.InvariantCulture);
                }
                local += rng.Next(10, 99).ToString(CultureInfo.InvariantCulture);
                if (local.Length > 48)
                    local = local.Substring(0, 48);
                return local + "@" + Pick(MailDomains, rng);
            }

            private static string SanitizeEmailLocal(string s)
            {
                if (string.IsNullOrWhiteSpace(s))
                    return string.Empty;
                var sb = new StringBuilder(s.Length);
                foreach (char c in s.Trim().ToLowerInvariant())
                {
                    if ((c >= 'a' && c <= 'z') || (c >= '0' && c <= '9'))
                        sb.Append(c);
                    else if ((c == '.' || c == '_' || c == '-') && sb.Length > 0 && sb[sb.Length - 1] != '.')
                        sb.Append('.');
                }
                string t = sb.ToString().Trim('.');
                return t;
            }
        }
    }
}
