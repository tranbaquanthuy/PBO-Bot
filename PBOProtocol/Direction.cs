namespace PBOProtocol
{
    /// <summary>
    /// Game-facing movement directions.
    ///
    /// Confirmed wire → on-screen behaviour (live client + manual move buttons, 2026):
    ///
    ///   Wire value 1 (DirLeft  / ProtoBuilder.DirLeft)  → character moves game-LEFT
    ///   Wire value 2 (DirRight / ProtoBuilder.DirRight) → character moves game-RIGHT
    ///   Wire value 3 (DirUp    / ProtoBuilder.DirUp)    → character moves game-UP
    ///   Wire value 4 (DirDown  / ProtoBuilder.DirDown)  → character moves game-DOWN
    ///
    /// Use <see cref="GameDirectionExtensions.ToWire"/> — maps each screen direction to the matching <c>Dir*</c> constant.
    ///
    /// Use the GameDirection enum for readable bot logic; call ToWire() to get the
    /// correct ProtoBuilder constant.
    /// </summary>
    public enum GameDirection
    {
        /// <summary>Character moves up on screen (wire = 3 = DirUp).</summary>
        Up,
        /// <summary>Character moves down on screen (wire = 4 = DirDown).</summary>
        Down,
        /// <summary>Character moves left on screen (wire = 1 = DirLeft).</summary>
        Left,
        /// <summary>Character moves right on screen (wire = 2 = DirRight).</summary>
        Right
    }

    public static class GameDirectionExtensions
    {
        /// <summary>Returns the PBO wire direction constant (for ProtoBuilder.BuildMovementPacket).</summary>
        public static int ToWire(this GameDirection dir)
        {
            switch (dir)
            {
                case GameDirection.Up:    return ProtoBuilder.DirUp;    // wire 3 → game UP
                case GameDirection.Down:  return ProtoBuilder.DirDown;  // wire 4 → game DOWN
                case GameDirection.Left:  return ProtoBuilder.DirLeft;  // wire 1 → game LEFT
                case GameDirection.Right: return ProtoBuilder.DirRight; // wire 2 → game RIGHT
                default:                  return ProtoBuilder.DirLeft;
            }
        }

        /// <summary>Returns the opposite direction (for return walks).</summary>
        public static GameDirection Opposite(this GameDirection dir)
        {
            switch (dir)
            {
                case GameDirection.Up:    return GameDirection.Down;
                case GameDirection.Down:  return GameDirection.Up;
                case GameDirection.Left:  return GameDirection.Right;
                case GameDirection.Right: return GameDirection.Left;
                default:                  return GameDirection.Right;
            }
        }

        /// <summary>Human-readable label showing both game direction and wire value.</summary>
        public static string ToLabel(this GameDirection dir)
        {
            switch (dir)
            {
                case GameDirection.Up:    return "game-UP(w3)";
                case GameDirection.Down:  return "game-DOWN(w4)";
                case GameDirection.Left:  return "game-LEFT(w1)";
                case GameDirection.Right: return "game-RIGHT(w2)";
                default:                  return "?(w?)";
            }
        }

        /// <summary>Applies the direction to a set of coordinates (game-LEFT decreases X, etc.).</summary>
        public static void ApplyToCoords(this GameDirection dir, ref int x, ref int y)
        {
            switch (dir)
            {
                case GameDirection.Up:    y--; break;
                case GameDirection.Down:  y++; break;
                case GameDirection.Left:  x--; break;
                case GameDirection.Right: x++; break;
            }
        }
    }
}
