using System.Collections.Generic;

namespace PBOProtocol
{
    /// <summary>One party slot from <c>OurPokemonMessage</c> (login or Our_Poke_Mess).</summary>
    public sealed class PboPartyPokemon
    {
        /// <param name="currentExp">Field 6 from <c>OurPokemonMessage</c>; <c>-1</c> if unknown (EXP column shows <c>?/</c>…).</param>
        /// <param name="expForNextLevel">Field 7; <c>0</c> or <c>-1</c> means hide EXP progress.</param>
        public PboPartyPokemon(
            long databaseId,
            int pokedexNum,
            int slot,
            int level,
            int currentHp,
            IReadOnlyList<PboPartyMove> moves,
            int currentExp = -1,
            int expForNextLevel = -1,
            int heldItemId = 0,
            bool isShiny = false,
            bool isAlpha = false)
        {
            DatabaseId = databaseId;
            PokedexNum = pokedexNum;
            Slot = slot;
            Level = level;
            CurrentHp = currentHp;
            Moves = moves ?? new PboPartyMove[0];
            CurrentExp = currentExp;
            ExpForNextLevel = expForNextLevel;
            HeldItemId = heldItemId;
            IsShiny = isShiny;
            IsAlpha = isAlpha;
        }

        public long DatabaseId { get; }
        public int PokedexNum { get; }
        public int Slot { get; }
        public int Level { get; }
        public int CurrentHp { get; private set; }

        /// <summary>Current EXP toward next level (<c>-1</c> until login/Our_Poke/Lev_Up supplies it).</summary>
        public int CurrentExp { get; }

        /// <summary>EXP required to reach the next level (from server; <c>-1</c>/<c>0</c> = not shown).</summary>
        public int ExpForNextLevel { get; }

        /// <summary>Held item id from <c>OurPokemonMessage.holdItemId</c> (field 16); 0 means no item.</summary>
        public int HeldItemId { get; }

        public bool IsShiny { get; }
        public bool IsAlpha { get; }

        /// <summary>Parsed from repeated <c>PokemonMoveMessage</c> (name + PP per slot).</summary>
        public IReadOnlyList<PboPartyMove> Moves { get; }

        internal void SetCurrentHp(int hp)
        {
            CurrentHp = hp;
        }

        public string MovesTooltip => PboPartyMove.FormatMoveList(Moves);

        /// <summary>Grid column: <c>cur/next</c>, <c>?/next</c>, or <c>—</c>.</summary>
        public string FormatExpColumn()
        {
            if (ExpForNextLevel <= 0)
                return "—";
            if (CurrentExp < 0)
                return "?/" + ExpForNextLevel;
            return CurrentExp + "/" + ExpForNextLevel;
        }

        /// <summary>Second line for tooltip: progress to next level.</summary>
        public string FormatExpTooltipLine()
        {
            if (ExpForNextLevel <= 0)
                return "";
            if (CurrentExp < 0)
                return "\n\nEXP: ? / " + ExpForNextLevel + " (gain EXP in battle to calibrate)";
            int need = ExpForNextLevel - CurrentExp;
            if (need <= 0)
                return "\n\nEXP: " + CurrentExp + " / " + ExpForNextLevel + " (ready to level)";
            return "\n\nEXP: " + CurrentExp + " / " + ExpForNextLevel + " · " + need + " to next level";
        }
    }
}
