using System.Globalization;

namespace PPOProtocol
{
    public class PokemonMove
    {
        public int Position { get; private set; }
        public int Id { get; private set; }
        public int MaxPoints { get; set; }
        public int CurrentPoints { get; set; }

        private readonly TextInfo ti = CultureInfo.CurrentCulture.TextInfo;

        public MovesManager.MoveData Data
        {
            get { return MovesManager.Instance.GetMoveData(Id); }
        }

        /// <summary>When <see cref="Pokemon.UseSfsMoveDictionaryFirstParsing"/> is on: true if the slot has no move-table name.</summary>
        public bool IsTemporaryMoveDisplay =>
            Pokemon.UseSfsMoveDictionaryFirstParsing && Id > 0 && (Data == null || string.IsNullOrEmpty(Data.Name));

        public string Name
        {
            get
            {
                var data = Data;
                if (data?.Name != null)
                    return ti.ToTitleCase(data.Name);
                if (Pokemon.UseSfsMoveDictionaryFirstParsing && Id > 0)
                    return "Move #" + Id + " (temporary)";
                return null;
            }
        }

        public string PP
        {
            get
            {
                return Name != null ? CurrentPoints + " / " + MaxPoints : "";
            }
        }

        public PokemonMove(int position, int id, int currentPoints, int maxPoints = -1)
        {
            Position = position;
            Id = id;
            if (maxPoints == -1)
                MaxPoints = currentPoints;
            else
                MaxPoints = maxPoints;
            CurrentPoints = currentPoints;
        }
    }
}
