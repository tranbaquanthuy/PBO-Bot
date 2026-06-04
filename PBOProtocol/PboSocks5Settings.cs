namespace PBOProtocol
{
    /// <summary>Optional SOCKS5 hop for <see cref="GameConnection"/> (TCP to game server through a proxy).</summary>
    public sealed class PboSocks5Settings
    {
        public PboSocks5Settings(string host, int port, string username = null, string password = null)
        {
            Host = host ?? string.Empty;
            Port = port;
            Username = username;
            Password = password;
        }

        public string Host { get; }
        public int Port { get; }
        public string Username { get; }
        public string Password { get; }
    }
}
