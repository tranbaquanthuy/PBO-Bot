namespace PBOProtocol
{
    /// <summary>
    /// Payload for <see cref="GameClient.ConnectToRegister"/> / <see cref="ProtoBuilder.BuildRegisterPacket"/>.
    /// Maps to <c>NetworkProtocol.proto</c> <c>RegisterMessage</c> + nested <c>SpriteSelectionMessage</c>.
    /// </summary>
    public sealed class PboRegisterAccountRequest
    {
        public PboRegisterAccountRequest(
            string userName,
            string password,
            string emailAddress,
            int gender = 1,
            int skin = 0,
            int eyes = 0,
            int hair = 0,
            int shirt = 0,
            int pants = 0,
            int shoe = 0)
        {
            UserName = userName ?? string.Empty;
            Password = password ?? string.Empty;
            EmailAddress = emailAddress ?? string.Empty;
            Gender = gender;
            Skin = skin;
            Eyes = eyes;
            Hair = hair;
            Shirt = shirt;
            Pants = pants;
            Shoe = shoe;
        }

        public string UserName { get; }
        public string Password { get; }
        public string EmailAddress { get; }
        public int Gender { get; }
        public int Skin { get; }
        public int Eyes { get; }
        public int Hair { get; }
        public int Shirt { get; }
        public int Pants { get; }
        public int Shoe { get; }

        /// <summary>True when username, password, and email are non-blank (server expects all three).</summary>
        public bool IsValid =>
            !string.IsNullOrWhiteSpace(UserName)
            && !string.IsNullOrWhiteSpace(Password)
            && !string.IsNullOrWhiteSpace(EmailAddress);
    }
}
