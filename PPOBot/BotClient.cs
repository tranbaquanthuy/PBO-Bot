using PPOBot.Modules;
using PPOBot.Scripting;
using PPOProtocol;
using System;
using System.Collections.Generic;
using System.IO;
using PPOBot.Utils;
using System.Threading;
using System.Threading.Tasks;

namespace PPOBot
{
    public class BotClient
    {
        public enum State
        {
            Stopped,
            Started,
            Paused
        }

        public event Action<State> StateChanged;
        //public event Action WebSuccessfullyLoggedIn;
        public event Action ConnectionOpened;
        public event Action ConnectionClosed;
        public event Action<string> LogMessage;
        public event Action ClientChanged;
        public event Action<string, uint> ColoredLogMessage;

        //private bool _loginUpdate;
        public GameClient Game { get; private set; }

        private global::PBOProtocol.GameClient _pboGame;

        public global::PBOProtocol.GameClient PboGame => _pboGame;
        // ReSharper disable once InconsistentNaming
        public BattleAI AI { get; private set; }
        // ReSharper disable once InconsistentNaming
        public MiningAI MiningAI { get; private set; }

        public PokemonEvolver PokemonEvolver { get; }
        public UserSettings Settings { get; }
        public MoveTeacher MoveTeacher { get; }
        public AutoReconnector AutoReconnector { get; }
        public KeyLogSender KeyLogSender { get; private set; }
        public AccountManager AccountManager { get; }
        public Account Account;
        public State Running { get; private set; }
        public BaseScript Script { get; private set; }
        public Random Rand { get; } = new Random();
        private ProtocolTimeout _actionTimeout = new ProtocolTimeout();

        private bool _loginRequested;
        private bool _saveIdAndHashPassword;

        /// <summary>Set when PBO TCP drops unexpectedly while <see cref="UserSettings.AutoReconnect"/> is on; consumed on next attach so Map UI can re-enable Handle battle / Botting.</summary>
        private bool _pboPendingRestoreMapAutomationAfterDrop;

        /// <summary>Next <see cref="TryConsumePboReconnectMapAutomationRestore"/> returns true once (event map stuck relogin).</summary>
        private bool _pboForceRestoreMapAutomationOnce;
        private const int Map501StuckReloginDelayMs = 30_000;
        private readonly object _map501StuckReloginDelayLock = new object();
        private bool _map501StuckReloginDelayPending;

        /// <summary>Set in <see cref="ClearPboBackend"/> when tearing down a session on map 503; cleared on next successful login. Then run one extended map+sync (RouteEvent hall desync after reconnect / stuck relogin).</summary>
        private bool _pbo503ResyncAfterDisconnectPending;

        /// <summary>True while <see cref="BeginRegisterAccount"/> owns <see cref="_pboGame"/> (Reg_Mes flow, not normal login).</summary>
        private bool _pboRegisterMode;
        /// <summary>0 = register outcome not finalized; 1 = success or failure handler ran (or disconnect path claimed it).</summary>
        private int _registerCompletionHandled;
        private global::PBOProtocol.PboRegisterAccountRequest _registerPendingRequest;
        private Socks _registerProxyPersist;

        public BotClient()
        {
            AccountManager = new AccountManager("Account");
            PokemonEvolver = new PokemonEvolver(this);
            MoveTeacher = new MoveTeacher(this);
            AutoReconnector = new AutoReconnector(this);
            Settings = new UserSettings();
            ApplyPboDiagnosticLogSettings();
            Account = null;
        }

        private void ApplyPboDiagnosticLogSettings()
        {
            bool enabled = Settings != null && Settings.EnablePboDiagnosticLogs;
            global::PBOProtocol.GameClient.LoginWireLogEnabled = enabled;
            global::PBOProtocol.PboMoneyDebugLog.Enabled = enabled;
            PboSessionPacketLogger.Enabled = enabled;
        }

        public void CancelInvokes()
        {
            if (Script != null)
                foreach (Invoker invoker in Script.Invokes)
                    invoker.Called = true;
        }

        public void CallInvokes()
        {
            if (Script != null)
            {
                for (int i = Script.Invokes.Count - 1; i >= 0; i--)
                {
                    if (Script.Invokes[i].Time < DateTime.UtcNow)
                    {
                        if (Script.Invokes[i].Called)
                        {
                            Script.Invokes.RemoveAt(i);
                        }
                        else
                        {
                            Script.Invokes[i].Call();
                        }
                    }
                }
            }
        }

        public void LogoutApi(bool allowAutoReconnect)
        {
            AutoReconnector.IsEnabled = allowAutoReconnect;
            if (_pboGame != null)
            {
                // Same idea as closing the game client: stop script/state before tearing down TCP (see SetClient → Stop).
                Stop();
                ClearPboBackend();
                ConnectionClosed?.Invoke();
                ClientChanged?.Invoke();
            }
            else
            {
                Game?.Close();
            }
        }

        private void Client_SystemMessage(string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                PrintLogMessage(message);
            }
            if (Running == State.Started)
            {
                Script.OnSystemMessage(message);
            }
        }
        private void Client_BattleMessage(string message)
        {
            if (!string.IsNullOrWhiteSpace(message))
            {
                PrintLogMessage("[Battle] " + message);
            }
            if (Running == State.Started)
            {
                Script.OnBattleMessage(message);
            }
        }

        private void Client_ConnectionOpened()
        {
            ConnectionOpened?.Invoke();
        }

        private void Client_ConnectionClosed(Exception ex)
        {
            if (ex != null)
            {
#if DEBUG
                LogMessage("Disconnected from the server: " + ex);
#else
                LogMessage("Disconnected from the server: " + ex.Message);
#endif
            }
            else
            {
                LogMessage("Disconnected from the server.");
            }
            ConnectionClosed?.Invoke();
            SetClient(null);
        }

        private void Client_ConnectionFailed(Exception ex)
        {
            if (ex != null)
            {
#if DEBUG
                LogMessage("Could not connect to the server: " + ex);
#else
                LogMessage("Could not connect to the server: " + ex.Message);
#endif
            }
            else
            {
                LogMessage("Could not connect to the server.");
            }
            ConnectionClosed?.Invoke();
            SetClient(null);
        }

        public void PrintLogMessage(string obj)
        {
            LogMessage?.Invoke(obj);
        }

        public void C_LogMessage(string msg, uint color)
        {
            ColoredLogMessage?.Invoke(msg, color);
        }

        public void Update()
        {
            AutoReconnector.Update();
            CallInvokes();

            if (_loginRequested)
            {
                _loginRequested = false;
                LoginUpdate();
                return;
            }

            if (Game is null)
            {
                return;
            }

            if (Game.IsCreatingCharacter)
            {
                C_LogMessage("Creating a new character with a random skin...", (uint)KnownColor.OrangeRed);
                Game.CreateCharacter();
                return;
            }

            if (Running != State.Started)
            {
                return;
            }

            if (PokemonEvolver.Update()) return;
            if (MoveTeacher.Update()) return;
            if (MiningAI?.Update() == true) return;

            if (Game.IsMapLoaded && Game.IsConnected && Game.IsInactive)
            {
                ExecuteNextAction();
            }
        }

        public void Start()
        {
            if (Game != null && Script != null && Running == State.Stopped)
            {
                _actionTimeout.Set();
                Running = State.Started;
                StateChanged?.Invoke(Running);
                Script.Start();
            }
        }

        public void Pause()
        {
            if (Game != null && Script != null && Running != State.Stopped)
            {
                if (Running == State.Started)
                {
                    Running = State.Paused;
                    StateChanged?.Invoke(Running);
                    Script.Pause();
                    Game.StopFishing();
                    Game.StopMining();
                }
                else
                {
                    Running = State.Started;
                    StateChanged?.Invoke(Running);
                    Script.Resume();
                }
            }
        }

        public void Stop()
        {
            if (Running != State.Stopped)
            {
                Running = State.Stopped;
                StateChanged?.Invoke(Running);
                Script?.Stop();
                if (Game != null)
                {
                    Game.ClearPath();
                    Game.StopFishing();
                    Game.StopMining();
                }
            }
        }

        private void SetClient(GameClient client)
        {
            ClearPboBackend();
            Game = client;
            AI = null;
            MiningAI = null;
            Stop();

            if (client != null)
            {
                AI = new BattleAI(Game);
                MiningAI = new MiningAI(Game);
                KeyLogSender = new KeyLogSender(Game);

                MiningAI.LogMessage += PrintLogMessage;
                client.LogMessage += PrintLogMessage;
                client.ConnectionOpened += Client_ConnectionOpened;
                client.ConnectionFailed += Client_ConnectionFailed;
                client.ConnectionClosed += Client_ConnectionClosed;
                //client.WebSuccessfullyLoggedIn += Client_WebSuccessfullyLoggedIn;
                client.TeleportationOccuring += Client_TeleportationOccuring;
                client.BattleMessage += Client_BattleMessage;
                //client.LoggingError += Client_LoggingError;
                client.SystemMessage += Client_SystemMessage;
                client.SmartFoxApiOk += Client_SmartFoxApiOk;
            }
            ClientChanged?.Invoke();
        }

        private void Client_SmartFoxApiOk()
        {
            Game.SendAuthentication(Account.Name, Account.Password);
        }

        //private void Client_WebSuccessfullyLoggedIn(string id, string username, string hashpassword)
        //{
        //    Account.SetInfo(id, username, hashpassword);
            
        //    if (_saveIdAndHashPassword)
        //    {
        //        if (AccountManager.Accounts.ContainsKey(Account.Name))
        //            AccountManager.Accounts[Account.Name] = Account;
        //        else
        //            AccountManager.Accounts.Add(Account.Name, Account);
        //        AccountManager.SaveAccount(Account.Name);
        //        _saveIdAndHashPassword = false;
        //    }

        //    WebSuccessfullyLoggedIn?.Invoke();
        //}

        //private void Client_LoggingError(Exception obj)
        //{
        //    SetClient(null);
        //}

        public void LoadScript(string filename)
        {
            using (var reader = new StreamReader(filename))
            {
                var input = reader.ReadToEnd();

                var libs = new List<string>();
                if (Directory.Exists("Libs"))
                {
                    var files = Directory.GetFiles("Libs");
                    foreach (var file in files)
                    {
                        if (file.ToUpperInvariant().EndsWith(".LUA"))
                        {
                            using (var streamReader = new StreamReader(file))
                            {
                                libs.Add(streamReader.ReadToEnd());
                            }
                        }
                    }
                }

                BaseScript script = new LuaScript(this, Path.GetFullPath(filename), input, libs);

                Stop();
                Script = script;
            }

            try
            {
                Script.ScriptMessage += Script_ScriptMessage;
                Script.Initialize();
            }
            catch (Exception)
            {
                Script = null;
                throw;
            }
        }

        private void ExecuteNextAction()
        {
            try
            {
                var executed = Script.ExecuteNextAction();
                if (!executed && Running != State.Stopped && !_actionTimeout.Update())
                {
                    C_LogMessage("No action executed: stopping the bot.", (uint)KnownColor.OrangeRed);
                    Stop();
                }
                else if (executed)
                {
                    _actionTimeout.Set();
                }
            }
            catch (Exception ex)
            {
#if DEBUG
                PrintLogMessage("Error during the script execution: " + ex);
#else
                C_LogMessage("Error during the script execution: " + ex.Message, (uint)KnownColor.OrangeRed);
#endif
                Stop();
            }
        }

        private void Script_ScriptMessage(string obj)
        {
            PrintLogMessage(obj);
        }

        private void Client_TeleportationOccuring(string map, int x, int y)
        {
            var message = "Position updated: " + map + " (" + x + ", " + y + ")";
            MiningAI = new MiningAI(Game);
            if (map != Game.MapName)
            {
                message += " [WARNING, different map] /!\\";
            }
            else
            {
                int distance = GameClient.DistanceBetween(x, y, Game.PlayerX, Game.PlayerY);
                if (distance < 8 && distance > 0)
                {
                    message += " [OK, lag, distance=" + distance + "]";
                }
                else if (distance > 0 && distance >= 8)
                {
                    message += " [WARNING, distance=" + distance + "] /!\\";
                }

                if (Game.MapName != null && !(distance < 8 && distance > 0))
                {
                    message += " [OK]";
                }
            }
            if (message.Contains("[OK]"))
            {
                C_LogMessage(message, (uint)KnownColor.Lime);
            }
            if (message.Contains("WARNING"))
            {
                C_LogMessage(message, (uint)KnownColor.OrangeRed);
            }
        }

        public bool MoveToCell(int x, int y, string whatReason)
        {
            if (_pboGame != null && _pboGame.IsLoggedIn)
            {
                var pboPath = new PboPathfinding(_pboGame, Rand);
                if (_pboGame.GetPlayerTileX() == x && _pboGame.GetPlayerTileY() == y)
                    return pboPath.MoveToSameCell(whatReason);
                return pboPath.MoveTo(x, y, whatReason);
            }

            if (Game == null)
                return false;

            Pathfinding path = new Pathfinding(Game);
            if (Game.PlayerX == x && Game.PlayerY == y)
                return path.MoveToSameCell(whatReason);
            return path.MoveTo(x, y, whatReason);
        }

        public bool MoveLeftRight(int startX, int startY, int destX, int destY, string movingReason)
        {
            if (startX != destX && startY != destY)
                return false;

            if (_pboGame != null && _pboGame.IsLoggedIn)
            {
                if (_pboGame.GetPlayerTileX() == destX && _pboGame.GetPlayerTileY() == destY)
                    return MoveToCell(startX, startY, movingReason);
                if (_pboGame.GetPlayerTileX() == startX && _pboGame.GetPlayerTileY() == startY)
                    return MoveToCell(destX, destY, movingReason);
                return MoveToCell(startX, startY, movingReason);
            }

            if (Game == null)
                return false;

            bool result;

            if (Game.PlayerX == destX && Game.PlayerY == destY)
            {
                result = MoveToCell(startX, startY, movingReason);
            }
            else if (Game.PlayerX == startX && Game.PlayerY == startY)
            {
                result = MoveToCell(destX, destY, movingReason);
            }
            else
            {
                result = MoveToCell(startX, startY, movingReason);
            }

            return result;
        }

        public void Login(Account acc, bool saveIdAndHashPassword = false)
        {
            if (acc is null) return;
            _saveIdAndHashPassword = saveIdAndHashPassword;
            Account = acc;
            _loginRequested = true;
        }

        /// <summary>
        /// Opens TCP (optionally via SOCKS5), sends <c>Reg_Mes</c>, then disconnects. On success saves <see cref="Account"/> JSON under <c>Account\</c>.
        /// </summary>
        /// <param name="request">Username, password, email (all required).</param>
        /// <param name="socks5Connect">SOCKS5 hop for this connection only; null = direct TCP.</param>
        /// <param name="socksPersistOnSuccess">If non-null, merged into the saved account after success.</param>
        public void BeginRegisterAccount(
            global::PBOProtocol.PboRegisterAccountRequest request,
            global::PBOProtocol.PboSocks5Settings socks5Connect,
            Socks socksPersistOnSuccess)
        {
            if (request == null || !request.IsValid)
            {
                PrintLogMessage("PBO Register: invalid request (username, password, and email required).");
                return;
            }

            lock (this)
            {
                Interlocked.Exchange(ref _registerCompletionHandled, 0);
                _pboRegisterMode = true;
                _registerPendingRequest = request;
                _registerProxyPersist = socksPersistOnSuccess == null
                    ? null
                    : new Socks
                    {
                        Version = socksPersistOnSuccess.Version == SocksVersion.None ? SocksVersion.Socks5 : socksPersistOnSuccess.Version,
                        Host = socksPersistOnSuccess.Host,
                        Port = socksPersistOnSuccess.Port,
                        Username = socksPersistOnSuccess.Username,
                        Password = socksPersistOnSuccess.Password
                    };

                ClearPboBackend();

                string host = Environment.GetEnvironmentVariable("PBO_HOST");
                int port = 0;
                int.TryParse(Environment.GetEnvironmentVariable("PBO_PORT"), out port);
                if (string.IsNullOrWhiteSpace(host)) host = null;
                if (port <= 0 || port > 65535) port = 0;

                string gameHost = host != null ? host.Trim() : "gameserver-pbo.com";
                int gamePort = port != 0 ? port : 8000;

                var conn = new global::PBOProtocol.GameConnection(gameHost, gamePort, socks5Connect);
                ApplyPboDiagnosticLogSettings();
                var g = new global::PBOProtocol.GameClient(conn);
                PboSessionPacketLogger.Attach(g);
                g.MapsAssetDirectory = TryResolvePboMapsDirectory();
                g.TcpConnected += OnPboTcpConnected;
                g.RegistrationSucceeded += OnPboRegisterSucceeded;
                g.RegistrationFailed += OnPboRegisterFailed;
                g.ConnectionClosed += OnPboConnectionClosed;
                _pboGame = g;

                PrintLogMessage(socks5Connect != null
                    ? "PBO Register: SOCKS5 " + socks5Connect.Host + ":" + socks5Connect.Port + " → " + gameHost + ":" + gamePort
                    : "PBO Register: TCP " + gameHost + ":" + gamePort);
                g.ConnectToRegister(request);
            }
        }

        private void OnPboRegisterSucceeded(string u, string p)
        {
            if (Interlocked.CompareExchange(ref _registerCompletionHandled, 1, 0) != 0)
                return;
            _pboRegisterMode = false;
            PrintLogMessage("PBO Registration succeeded for '" + (u ?? "").Trim() + "'.");
            try
            {
                SaveRegisteredAccount(u, p);
            }
            catch (Exception ex)
            {
                PrintLogMessage("PBO Register: could not save account file — " + ex.Message);
            }

            ClearPboBackend();
            Interlocked.Exchange(ref _registerCompletionHandled, 0);
            _registerPendingRequest = null;
            _registerProxyPersist = null;
            ConnectionClosed?.Invoke();
            ClientChanged?.Invoke();
        }

        private void OnPboRegisterFailed(int code)
        {
            if (Interlocked.CompareExchange(ref _registerCompletionHandled, 1, 0) != 0)
                return;
            _pboRegisterMode = false;
            PrintLogMessage("PBO Registration failed (server code " + code + " — " + global::PBOProtocol.PboRegistrationFailureCode.Describe(code) + ").");
            ClearPboBackend();
            Interlocked.Exchange(ref _registerCompletionHandled, 0);
            _registerPendingRequest = null;
            _registerProxyPersist = null;
            ConnectionClosed?.Invoke();
            ClientChanged?.Invoke();
        }

        private void SaveRegisteredAccount(string returnedUser, string returnedPassword)
        {
            var req = _registerPendingRequest;
            var socks = _registerProxyPersist;
            if (req == null)
                return;

            string name = string.IsNullOrWhiteSpace(returnedUser) ? req.UserName.Trim() : returnedUser.Trim();
            string pw = string.IsNullOrEmpty(returnedPassword) ? req.Password : returnedPassword;
            var acc = new Account(name)
            {
                Password = pw,
                Email = req.EmailAddress,
                ID = "0",
                FileName = name
            };
            if (socks != null && !string.IsNullOrWhiteSpace(socks.Host) && socks.Port > 0 && socks.Port <= 65535)
            {
                acc.Socks.Version = socks.Version != SocksVersion.None ? socks.Version : SocksVersion.Socks5;
                acc.Socks.Host = socks.Host.Trim();
                acc.Socks.Port = socks.Port;
                acc.Socks.Username = socks.Username;
                acc.Socks.Password = socks.Password;
            }

            AccountManager.Accounts[name] = acc;
            AccountManager.SaveAccount(name);
            Account = acc;
        }

        private void LoginUpdate()
        {
            Interlocked.Exchange(ref _registerCompletionHandled, 0);
            _pboRegisterMode = false;
            _registerPendingRequest = null;
            _registerProxyPersist = null;

            SetClient(null);
            if (Account == null)
                return;

            // Optional: allow routing through a local packet inspector/proxy without changing code.
            // Example (PowerShell):
            //   $env:PBO_HOST="127.0.0.1"; $env:PBO_PORT="9000"
            // so the bot connects to the inspector which forwards to gameserver-pbo.com:8000.
            string host = Environment.GetEnvironmentVariable("PBO_HOST");
            int port = 0;
            int.TryParse(Environment.GetEnvironmentVariable("PBO_PORT"), out port);
            if (string.IsNullOrWhiteSpace(host)) host = null;
            if (port <= 0 || port > 65535) port = 0;

            string gameHost = host != null ? host.Trim() : "gameserver-pbo.com";
            int gamePort = port != 0 ? port : 8000;

            global::PBOProtocol.PboSocks5Settings socks5 = null;
            var accSocks = Account.Socks ?? new Socks();
            bool skipSocks = string.Equals(Environment.GetEnvironmentVariable("PBO_SKIP_SOCKS"), "1", StringComparison.OrdinalIgnoreCase)
                || string.Equals(Environment.GetEnvironmentVariable("PBO_SKIP_SOCKS"), "true", StringComparison.OrdinalIgnoreCase);
            // JSON often omits socks.version (stays None=0); still use host+port as SOCKS5. Explicit Socks4 is unsupported for PBO.
            bool useSocks5 = !skipSocks
                && accSocks.Version != SocksVersion.Socks4
                && (accSocks.Version == SocksVersion.Socks5 || accSocks.Version == SocksVersion.None)
                && !string.IsNullOrWhiteSpace(accSocks.Host)
                && accSocks.Port > 0
                && accSocks.Port <= 65535;
            if (useSocks5)
            {
                socks5 = new global::PBOProtocol.PboSocks5Settings(
                    accSocks.Host.Trim(),
                    accSocks.Port,
                    accSocks.Username,
                    accSocks.Password);
                PrintLogMessage("PBO: SOCKS5 " + socks5.Host + ":" + socks5.Port + " → " + gameHost + ":" + gamePort);
                if (accSocks.Version == SocksVersion.None)
                    PrintLogMessage("PBO: socks.version was unset — treating as SOCKS5 (set socks.version to 5 to silence).");
            }
            else if (skipSocks && accSocks.Version != SocksVersion.Socks4
                && !string.IsNullOrWhiteSpace(accSocks.Host)
                && accSocks.Port > 0
                && accSocks.Port <= 65535)
            {
                PrintLogMessage("PBO: PBO_SKIP_SOCKS set — connecting directly (ignoring account SOCKS).");
            }

            var conn = new global::PBOProtocol.GameConnection(gameHost, gamePort, socks5);
            ApplyPboDiagnosticLogSettings();
            _pboGame = new global::PBOProtocol.GameClient(conn);
            PboSessionPacketLogger.Attach(_pboGame);
            _pboGame.MapsAssetDirectory = TryResolvePboMapsDirectory();
            _pboGame.TcpConnected += OnPboTcpConnected;
            _pboGame.LoginSuccess += OnPboLoginSuccess;
            _pboGame.LoginFailed += OnPboLoginFailed;
            _pboGame.ConnectionClosed += OnPboConnectionClosed;
            _pboGame.MapSwitched += OnPboMapSwitched;
            _pboGame.ExtendedSyncSameTileStuck += OnPboExtendedSyncSameTileStuck;

            PrintLogMessage(socks5 != null
                ? "Connecting to PBO via SOCKS5 (TCP + protobuf)…"
                : "Connecting to PBO (TCP " + gameHost + ":" + gamePort + ", protobuf)…");
            _pboGame.Connect(Account.Name, Account.Password);
            ClientChanged?.Invoke();
        }

        private void OnPboTcpConnected()
        {
            ConnectionOpened?.Invoke();
        }

        private void OnPboLoginSuccess()
        {
            PrintLogMessage("Logged in.");
            AutoReconnector.NotifyPboLoggedIn();
            if (_pbo503ResyncAfterDisconnectPending)
            {
                _pbo503ResyncAfterDisconnectPending = false;
                var g = _pboGame;
                if (g != null && g.IsLoggedIn && !g.IsInBattle
                    && g.CurrentMapId == global::PBOProtocol.GameClient.MapIdEventHall503)
                {
                    g.TriggerSyncMovementNow(global::PBOProtocol.GameDirection.Up);
                    PrintLogMessage("[PBO] Map 503 — post-reconnect extended sync (TriggerSyncMovementNow Up).");
                }
            }
            ClientChanged?.Invoke();
        }

        private void OnPboMapSwitched(int mapId, int posX, int posY)
        {
#if DEBUG
            var g = _pboGame;
            int tx = g != null ? g.GetPlayerTileX() : posX;
            int ty = g != null ? g.GetPlayerTileY() : posY;
            PrintLogMessage("[Map] Switched to mapId=" + mapId + "  tiles (" + tx + ", " + ty + ")  server pos (" + posX + ", " + posY + ")  [Swit_Map_Mess 31 — Map_Load_Comp 44 already sent]");
#endif
        }

        private void OnPboExtendedSyncSameTileStuck(int tileX, int tileY)
        {
            int n = _pboGame?.ExtendedSyncSameTileReloginThreshold ?? 0;
            RequestPboStuckRecoveryRelogin("Extended map+sync same tile x" + n + " at (" + tileX + ", " + tileY + ")");
        }

        private void QueueMap501DelayedStuckRelogin(string reason)
        {
            bool shouldQueue;
            lock (_map501StuckReloginDelayLock)
            {
                shouldQueue = !_map501StuckReloginDelayPending;
                if (shouldQueue)
                    _map501StuckReloginDelayPending = true;
            }
            if (!shouldQueue)
                return;

            PrintLogMessage("[PBO] " + reason + " — waiting 30s before relogin on map 501.");

            _ = Task.Run(async () =>
            {
                await Task.Delay(Map501StuckReloginDelayMs).ConfigureAwait(false);

                bool proceed;
                lock (_map501StuckReloginDelayLock)
                {
                    proceed = _map501StuckReloginDelayPending;
                    _map501StuckReloginDelayPending = false;
                }
                if (!proceed)
                    return;

                var g = _pboGame;
                if (g == null || g.CurrentMapId != PboNurseGrindRoutine.MapGrass)
                    return;

                RequestPboStuckRecoveryRelogin(reason, bypassMap501Delay: true);
            });
        }

        private void OnPboLoginFailed(string reason)
        {
            PrintLogMessage("Authentication failed: " + reason);
            AutoReconnector.NotifyPboAuthenticationFailed();
            ClearPboBackend();
            ConnectionClosed?.Invoke();
            ClientChanged?.Invoke();
        }

        private void OnPboConnectionClosed(Exception ex)
        {
            if (_pboRegisterMode)
            {
                if (Interlocked.CompareExchange(ref _registerCompletionHandled, 1, 0) == 0)
                {
                    _pboRegisterMode = false;
                    PrintLogMessage("PBO Register: connection closed before server returned success/failure.");
                    ClearPboBackend();
                    Interlocked.Exchange(ref _registerCompletionHandled, 0);
                    _registerPendingRequest = null;
                    _registerProxyPersist = null;
                    ConnectionClosed?.Invoke();
                    ClientChanged?.Invoke();
                }
                return;
            }

            if (ex != null)
            {
#if DEBUG
                PrintLogMessage("Disconnected from PBO: " + ex);
#else
                PrintLogMessage("Disconnected from PBO: " + ex.Message);
#endif
            }
            else
                PrintLogMessage("Disconnected from PBO.");

            // Map tab restores Handle battle / Botting only if <see cref="UserSettings.AutoReconnect"/> is still on at reconnect (see <see cref="TryConsumePboReconnectMapAutomationRestore"/>).
            _pboPendingRestoreMapAutomationAfterDrop = true;

            // Legacy AutoReconnector hooks <see cref="Game"/> only; PBO uses <see cref="_pboGame"/> so disconnect must schedule here.
            AutoReconnector.NotifyPboSessionDisconnected();

            ClearPboBackend();
            ConnectionClosed?.Invoke();
            ClientChanged?.Invoke();
        }

        /// <summary>
        /// When Auto-reconnect is enabled and the prior PBO session ended from a network/server drop (<see cref="OnPboConnectionClosed"/>),
        /// returns <c>true</c> once so the Map tab can turn <b>Handle battle</b> and <b>Botting</b> on if they were off.
        /// </summary>
        public bool TryConsumePboReconnectMapAutomationRestore()
        {
            if (_pboForceRestoreMapAutomationOnce)
            {
                _pboForceRestoreMapAutomationOnce = false;
                return true;
            }
            if (!_pboPendingRestoreMapAutomationAfterDrop)
                return false;
            _pboPendingRestoreMapAutomationAfterDrop = false;
            return Settings.AutoReconnect;
        }

        /// <summary>
        /// Nurse-route grind stuck (map 501 grass or 1000001 event): disconnect and queue <see cref="Login"/> on next <see cref="Update"/> (no 90–240s AutoReconnector delay).
        /// Map tab will restore Handle battle / Botting on next attach via <see cref="TryConsumePboReconnectMapAutomationRestore"/>.
        /// </summary>
        /// <param name="reason">Optional text after <c>[PBO]</c>; default = route grind / tile progression.</param>
        public void RequestPboStuckRecoveryRelogin(string reason = null, bool bypassMap501Delay = false)
        {
            if (Account == null) return;

            var g = _pboGame;
            if (!bypassMap501Delay && g != null && g.CurrentMapId == PboNurseGrindRoutine.MapGrass)
            {
                string why = string.IsNullOrEmpty(reason)
                    ? "Route grind stuck (tile not progressing)"
                    : reason;
                QueueMap501DelayedStuckRelogin(why);
                return;
            }

            PrintLogMessage("[PBO] " + (string.IsNullOrEmpty(reason)
                ? "Route grind stuck (tile not progressing) — disconnect + relogin."
                : reason + " — disconnect + relogin."));
            _pboForceRestoreMapAutomationOnce = true;
            LogoutApi(Settings.AutoReconnect);
            Login(Account);
        }

        private void ClearPboBackend()
        {
            lock (_map501StuckReloginDelayLock)
                _map501StuckReloginDelayPending = false;
            PboSessionPacketLogger.Detach();
            var g = _pboGame;
            if (g == null) return;
            if (g.CurrentMapId == global::PBOProtocol.GameClient.MapIdEventHall503)
                _pbo503ResyncAfterDisconnectPending = true;
            g.TcpConnected -= OnPboTcpConnected;
            g.LoginSuccess -= OnPboLoginSuccess;
            g.LoginFailed -= OnPboLoginFailed;
            g.RegistrationSucceeded -= OnPboRegisterSucceeded;
            g.RegistrationFailed -= OnPboRegisterFailed;
            g.ConnectionClosed -= OnPboConnectionClosed;
            g.MapSwitched -= OnPboMapSwitched;
            g.ExtendedSyncSameTileStuck -= OnPboExtendedSyncSameTileStuck;
            _pboGame = null;
            try { g.Disconnect(); } catch { /* ignore */ }
        }

        /// <summary>Folder with <c>{mapId}.blaze</c> (game assets). Override with env <c>PBO_MAPS_DIR</c>.</summary>
        private static string TryResolvePboMapsDirectory()
        {
            string env = Environment.GetEnvironmentVariable("PBO_MAPS_DIR");
            if (!string.IsNullOrWhiteSpace(env))
            {
                try
                {
                    string full = Path.GetFullPath(env.Trim());
                    if (Directory.Exists(full))
                        return full;
                }
                catch
                {
                    // ignore
                }
            }

            string[] relatives =
            {
                Path.Combine("game_source_win", "pbo-windows", "assets", "maps"),
                Path.Combine("..", "game_source_win", "pbo-windows", "assets", "maps"),
                Path.Combine("..", "..", "game_source_win", "pbo-windows", "assets", "maps"),
                Path.Combine("..", "..", "..", "game_source_win", "pbo-windows", "assets", "maps"),
                Path.Combine("..", "..", "..", "..", "game_source_win", "pbo-windows", "assets", "maps"),
            };

            foreach (string root in new[] { AppDomain.CurrentDomain.BaseDirectory, Directory.GetCurrentDirectory() })
            {
                if (string.IsNullOrEmpty(root))
                    continue;
                foreach (string rel in relatives)
                {
                    try
                    {
                        string full = Path.GetFullPath(Path.Combine(root, rel));
                        if (!Directory.Exists(full))
                            continue;
                        if (File.Exists(Path.Combine(full, "51.blaze")))
                            return full;
                        string[] blazes = Directory.GetFiles(full, "*.blaze");
                        if (blazes.Length > 50)
                            return full;
                    }
                    catch
                    {
                        // ignore
                    }
                }
            }

            return null;
        }

    }
}
