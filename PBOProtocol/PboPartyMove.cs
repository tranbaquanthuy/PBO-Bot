using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace PBOProtocol
{
    /// <summary>One move slot from <c>PokemonMoveMessage</c> inside <c>OurPokemonMessage.moves</c> (field 4).</summary>
    public sealed class PboPartyMove
    {
        public PboPartyMove(int moveId, string name, int pp, int maxPp, int slotNum)
        {
            MoveId = moveId;
            Name = name ?? "";
            Pp = pp;
            MaxPp = maxPp;
            SlotNum = slotNum;
        }

        public int MoveId { get; }
        public string Name { get; }
        public int Pp { get; }
        public int MaxPp { get; }
        public int SlotNum { get; }

        public static string FormatMoveList(IReadOnlyList<PboPartyMove> moves)
        {
            if (moves == null || moves.Count == 0)
                return "Moves: (none in packet)";
            var sb = new StringBuilder();
            foreach (var m in moves.OrderBy(x => x.SlotNum))
            {
                string label = string.IsNullOrEmpty(m.Name) ? ("#" + m.MoveId) : m.Name;
                sb.AppendLine(label + "  PP " + m.Pp + "/" + m.MaxPp + "  (slot " + m.SlotNum + ")");
            }
            return sb.ToString().TrimEnd();
        }
    }
}
