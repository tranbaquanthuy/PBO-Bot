using System;

namespace PPOBot.Modules
{
    public class AutoReconnector
    {
        public const int MinDelay = 90;
        public const int MaxDelay = 240;

        public event Action<bool> StateChanged;

        private bool _isEnabled;
        public bool IsEnabled
        {
            get => _isEnabled;

            set
            {
                if (_isEnabled == value)
                {
                    return;
                }

                _isEnabled = value;
                StateChanged?.Invoke(value);
                if (!value)
                    _reconnecting = false;
                else
                    TryScheduleReconnectIfIdleAndDisconnected();
            }
        }

        private readonly BotClient _bot;
        public bool _reconnecting;
        private DateTime _autoReconnectTimeout;

        public AutoReconnector(BotClient bot)
        {
            _bot = bot;
            _bot.ClientChanged += Bot_ClientChanged;
        }

        private void Bot_ClientChanged()
        {
            if (_bot.Game is null) return;
            _bot.Game.ConnectionClosed += Client_ConnectionClosed;
            _bot.Game.ConnectionFailed += Client_ConnectionClosed;
            _bot.Game.LoggedIn += Client_LoggedIn;
            _bot.Game.AuthenticationFailed += Client_AuthenticationFailed;
        }

        public void Update()
        {
            if (IsEnabled != true || !_reconnecting || (_bot.Game != null && _bot.Game.IsConnected))
            {
                return;
            }

            // PBO uses <see cref="BotClient.PboGame"/> only — <see cref="BotClient.Game"/> stays null.
            if (_bot.PboGame != null)
                return;

            if (_autoReconnectTimeout >= DateTime.UtcNow)
            {
                return;
            }

            if (_bot.Account == null)
            {
                _reconnecting = false;
                return;
            }

            _bot.PrintLogMessage("Reconnecting...");
            _bot.Login(_bot.Account);
            _autoReconnectTimeout = DateTime.UtcNow.AddSeconds(_bot.Rand.Next(MinDelay, MaxDelay + 1));
        }

        /// <summary>PBO TCP/protobuf session ended (not legacy <see cref="BotClient.Game"/>).</summary>
        public void NotifyPboSessionDisconnected()
        {
            ScheduleReconnectAfterDrop(longDelay: true);
        }

        /// <summary>Successful PBO login after a scheduled reconnect (legacy uses <see cref="Client_LoggedIn"/>).</summary>
        public void NotifyPboLoggedIn() => CompleteScheduledReconnect();

        /// <summary>PBO login failed after a connect attempt.</summary>
        public void NotifyPboAuthenticationFailed() => CancelScheduledReconnectAndDisableAuto();

        private void TryScheduleReconnectIfIdleAndDisconnected()
        {
            if (!IsEnabled || _bot.Account == null || _reconnecting) return;
            bool legacyConnected = _bot.Game != null && _bot.Game.IsConnected;
            bool pboConnected = _bot.PboGame != null && _bot.PboGame.IsLoggedIn;
            if (legacyConnected || pboConnected) return;
            ScheduleReconnectAfterDrop(longDelay: false);
        }

        private void ScheduleReconnectAfterDrop(bool longDelay)
        {
            if (!IsEnabled) return;
            _reconnecting = true;
            if (longDelay)
            {
                var seconds = _bot.Rand.Next(MinDelay, MaxDelay + 1);
                _autoReconnectTimeout = DateTime.UtcNow.AddSeconds(seconds);
                _bot.PrintLogMessage("Reconnecting in " + seconds + " seconds.");
            }
            else
            {
                _autoReconnectTimeout = DateTime.UtcNow;
                _bot.PrintLogMessage("Auto-reconnect: connecting now.");
            }
        }

        private void Client_ConnectionClosed(Exception ex)
        {
            ScheduleReconnectAfterDrop(longDelay: true);
        }

        private void Client_LoggedIn() => CompleteScheduledReconnect();

        private void Client_AuthenticationFailed(string msg) => CancelScheduledReconnectAndDisableAuto();

        private void CompleteScheduledReconnect()
        {
            if (!_reconnecting) return;
            _bot.Start();
            _reconnecting = false;
        }

        private void CancelScheduledReconnectAndDisableAuto()
        {
            IsEnabled = false;
            _reconnecting = false;
        }
    }
}
