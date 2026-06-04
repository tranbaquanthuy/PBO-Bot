using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Xml;

namespace PPOProtocol
{
    public class Pokemon
    {
        /// <summary>
        /// When true: prefer moves present in <see cref="MovesManager"/> before accepting raw numeric ids, then fill unknown ids with temporary display names.
        /// When false (default): legacy single-pass SFS move parsing and original <see cref="PokemonMove.Name"/> behavior.
        /// </summary>
        public static bool UseSfsMoveDictionaryFirstParsing { get; set; }

        public string Form { get; }
        public int Uid { get; set; }
        public int UniqueId { get; private set; }
        public string OriginalTrainer { get; }
        public PokemonAbility Ability { get; set; }
        public int AbilityLength { get; set; }
        public string Ailment { get; set; }
        private string _itemHeld;

        public int AbilityNo { get; set; }

        public string ItemHeld {
            get
            {
                if (_itemHeld is null)
                    return "";
                else if (_itemHeld.ToLowerInvariant() == "none")
                    return "";
                else
                    return _itemHeld;
            }
            set
            {
                _itemHeld = value;
            }
        }
        public string Name => PokemonNamesManager.Instance.Names[Id];

        public string Health => CurrentHealth + "/" + MaxHealth;
        public int Id { get; }
        public int Level => Experience.CurrentLevel;
        public bool IsShiny { get; }
        public PokemonExperience Experience { get; set; }

        public string Nature
        {
            get
            {
                if (_nature != null)
                    return _nature.FirstOrDefault().ToString().ToUpper() + _nature.Substring(1);
                return _nature;
            }
        }

        private string _nature;
        public PokemonStats Stats { get; }
        public PokemonStats IV { get; }
        public PokemonStats EV { get; }
        public PokemonType Type1 { get; set; }
        public PokemonType Type2 { get; set; }
        public int MaxHealth { get; set; }
        public int CurrentHealth { get; set; }
        public int Happiness { get; }
        public string Gender => "Unknown";
        public PokemonMove[] Moves { get; set; }
        public bool IsRare { get; set; }
        public string Types
        {
            get
            {
                if (Type2 == PokemonType.None)
                    return Type1.ToString();
                else
                    return Type1.ToString() + "/" + Type2.ToString();
            }
        }
        private string _status;
        public string Status
        {
            get
            {
                return CurrentHealth == 0 ? "KO" : _status;
            }
            set
            {
                _status = value;
            }
        }
        int level = -1;
        int exp = -1;
        int totalExp = -1;
        public Pokemon(XmlNodeList node)
        {
            if (node is null)
                return;
            int damnR = int.MinValue;
            EV = new PokemonStats();
            IV = new PokemonStats();
            Stats = new PokemonStats();
            Moves = new PokemonMove[4];
            foreach (XmlNode no in node)
            {
                if (!int.TryParse(no.Attributes[0].Value, out damnR))
                {
                    if (no.Attributes[0].Value.ToLowerInvariant() == "moves")
                    {
                        foreach (XmlElement el in no)
                        {
                            switch (el.GetAttribute("n"))
                            {
                                case "3":
                                    Moves[3] = new PokemonMove(4, Convert.ToInt32(el.InnerText), 999); //Infinite PP lol
                                    break;
                                case "2":
                                    Moves[2] = new PokemonMove(3, Convert.ToInt32(el.InnerText), 999); //Infinite PP lol
                                    break;
                                case "1":
                                    Moves[1] = new PokemonMove(2, Convert.ToInt32(el.InnerText), 999); //Infinite PP lol
                                    break;
                                case "0":
                                    Moves[0] = new PokemonMove(1, Convert.ToInt32(el.InnerText), 999); //Infinite PP lol
                                    break;
                            }
                        }
                    }
                    else
                    {
                        switch (no.Attributes[0].Value)
                        {
                            //normal
                            case "id":
                                Id = Convert.ToInt32(no.InnerText);
                                break;
                            case "heldItem":
                                _itemHeld = no.InnerText;
                                break;
                            case "currentHp":
                                CurrentHealth = Convert.ToInt32(no.InnerText);
                                break;
                            case "hp":
                                MaxHealth = Convert.ToInt32(no.InnerText);
                                Stats.Health = Convert.ToInt32(no.InnerText);
                                break;
                            case "uniqueId":
                                UniqueId = Convert.ToInt32(no.InnerText);
                                break;
                            case "nature":
                                _nature = no.InnerText;
                                break;
                            case "ability":
                                AbilityNo = Convert.ToInt32(no.InnerText);
                                Ability = new PokemonAbility(AbilityNo);
                                break;
                            case "ailment":
                                Ailment = no.InnerText;
                                break;
                            case "ailmentLength":
                                AbilityLength = Convert.ToInt32(no.InnerText);
                                break;
                            case "exp":
                                exp = Convert.ToInt32(no.InnerText);
                                break;
                            case "level":
                                level = Convert.ToInt32(no.InnerText);
                                break;
                            case "totalExp":
                                totalExp = Convert.ToInt32(no.InnerText);
                                break;
                            case "originalCatcher":
                                OriginalTrainer = no.InnerText;
                                break;
                            case "happiness":
                                Happiness = Convert.ToInt32(no.InnerText);
                                break;
                            case "form":
                                Form = no.InnerText;
                                break;
                            case "status":
                                Status = no.InnerText;
                                break;
                            case "shiny":
                                IsShiny = no.InnerText != "0";
                                break;
                            //stat
                            case "attack":
                                Stats.Attack = Convert.ToInt32(no.InnerText);
                                break;
                            case "speed":
                                Stats.Speed = Convert.ToInt32(no.InnerText);
                                break;
                            case "defense":
                                Stats.Defence = Convert.ToInt32(no.InnerText);
                                break;
                            case "specialAttack":
                                Stats.SpAttack = Convert.ToInt32(no.InnerText);
                                break;
                            case "specialDefense":
                                Stats.SpDefence = Convert.ToInt32(no.InnerText);
                                break;
                            //iv
                            case "attackIV":
                                IV.Attack = Convert.ToInt32(no.InnerText);
                                break;
                            case "speedIV":
                                IV.Speed = Convert.ToInt32(no.InnerText);
                                break;
                            case "defenseIV":
                                IV.Defence = Convert.ToInt32(no.InnerText);
                                break;
                            case "specialAttackIV":
                                IV.SpAttack = Convert.ToInt32(no.InnerText);
                                break;
                            case "specialDefenseIV":
                                IV.SpDefence = Convert.ToInt32(no.InnerText);
                                break;
                            case "hpIV":
                                IV.Health = Convert.ToInt32(no.InnerText);
                                break;
                            //ev
                            case "attackEV":
                                EV.Attack = Convert.ToInt32(no.InnerText);
                                break;
                            case "speedEV":
                                EV.Speed = Convert.ToInt32(no.InnerText);
                                break;
                            case "defenseEV":
                                EV.Defence = Convert.ToInt32(no.InnerText);
                                break;
                            case "specialAttackEV":
                                EV.SpAttack = Convert.ToInt32(no.InnerText);
                                break;
                            case "specialDefenseEv":
                                EV.SpDefence = Convert.ToInt32(no.InnerText);
                                break;
                            case "hpEV":
                                EV.Health = Convert.ToInt32(no.InnerText);
                                break;
                        }
#if DEBUG
                    Console.WriteLine($"Name: {no.Attributes[0].Value} - Value:{no.InnerText}");
#endif
                    }
                }
            }
            Experience = new PokemonExperience(level, exp, totalExp);
            Type1 = TypesManager.Instance.Type1[Id];
            Type2 = TypesManager.Instance.Type2[Id];
        }
        internal Pokemon(string[] data)
        {
            if (data[0] != "")
                UniqueId = Convert.ToInt32(data[0]);
            if (data[32] != "")
                Id = Convert.ToInt32(data[32]);
            if (data[7] != "")
                MaxHealth = Convert.ToInt32(data[7]);
            if (data[27] != "")
                CurrentHealth = Convert.ToInt32(data[27]);
            if (data[31] != "" && data[29] != "" && data[28] != "")
                Experience = new PokemonExperience(Convert.ToInt32(data[31]), Convert.ToInt32(data[29]), Convert.ToInt32(data[28]));
            IsShiny = (data[30].ToLowerInvariant() == "true");
            Status = data[36];

            Moves = new PokemonMove[4];
            if (data[21] != "")
                Moves[0] = new PokemonMove(1, Convert.ToInt32(data[21]), 999, 999); //Infinite PP lol
            if (data[22] != "")
                Moves[1] = new PokemonMove(2, Convert.ToInt32(data[22]), 999, 999);
            if (data[23] != "")
                Moves[2] = new PokemonMove(3, Convert.ToInt32(data[23]), 999, 999);
            if (data[24] != "")
                Moves[3] = new PokemonMove(4, Convert.ToInt32(data[24]), 999, 999);

            OriginalTrainer = data[38];
            Form = data[39];

            _nature = data[20];
            if (data[35] != "")
            {
                AbilityNo = Convert.ToInt32(data[35]);
                Ability = new PokemonAbility(AbilityNo);
            }
            if (data[37] != "")
                AbilityLength = Convert.ToInt32(data[37]);
            if (data[1] != "")
                Happiness = Convert.ToInt32(data[1]);
            ItemHeld = data[34];
            if (data[2] != "")
                Stats = new PokemonStats(data, 2, MaxHealth);
            Ailment = data[36];
            if (data[14] != "")
                IV = new PokemonStats(data, 14);
            if (data[8] != "")
                EV = new PokemonStats(data, 8);

            Type1 = TypesManager.Instance.Type1[Id];
            Type2 = TypesManager.Instance.Type2[Id];
        }
        public void UpdateHealth(int max, int current)
        {
            MaxHealth = max;
            CurrentHealth = current;
        }

        internal Pokemon(Dictionary<string, object> sfs)
        {
            EV = new PokemonStats();
            IV = new PokemonStats();
            Stats = new PokemonStats();
            Moves = new PokemonMove[4];

            string gn = SfsGet<string>(sfs, "gn");
            string sid = SfsGet<string>(sfs, "sid");
            Id = PokemonNamesManager.Instance.GetIdByName(gn);
            if (Id == 0 && !string.IsNullOrEmpty(sid))
                Id = PokemonNamesManager.Instance.GetIdByName(sid);

            UniqueId = SfsGet<int>(sfs, "mid");
            CurrentHealth = SfsGet<int>(sfs, "chp");

            // In the SFS2X team payload, field "h" is happiness (0-255), not max HP.
            // The server does not appear to provide max HP directly here, so when no
            // explicit max HP field exists we display HP as current/current (like the client UI).
            int maybeHappiness = SfsGet<int>(sfs, "h");
            int explicitMaxHp = 0;
            if (sfs.ContainsKey("mhp")) explicitMaxHp = SfsGet<int>(sfs, "mhp");
            else if (sfs.ContainsKey("hp")) explicitMaxHp = SfsGet<int>(sfs, "hp");
            else if (sfs.ContainsKey("maxHp")) explicitMaxHp = SfsGet<int>(sfs, "maxHp");

            if (explicitMaxHp > 0)
                MaxHealth = explicitMaxHp;
            else
                MaxHealth = CurrentHealth; // fallback: match client display
            _nature = SfsGet<string>(sfs, "n");
            IsShiny = SfsGet<bool>(sfs, "shy") || SfsGet<int>(sfs, "s") == 1;
            OriginalTrainer = SfsGet<string>(sfs, "cb") ?? "";
            Form = SfsGet<string>(sfs, "f") ?? "";

            string abilityStr = SfsGet<string>(sfs, "a");
            if (!string.IsNullOrEmpty(abilityStr))
            {
                AbilityNo = 0;
                Ability = new PokemonAbility(0);
            }

            string heldItem = SfsGet<string>(sfs, "hi");
            ItemHeld = heldItem ?? "";

            int level = SfsGet<int>(sfs, "l");
            int exp = SfsGet<int>(sfs, "exp");
            int totalExp = SfsGet<int>(sfs, "txp");
            Experience = new PokemonExperience(level, exp, totalExp);

            if (sfs.ContainsKey("iv") && sfs["iv"] is Dictionary<string, object> ivD)
            {
                IV.Health = SfsGet<int>(ivD, "hp");
                IV.Attack = SfsGet<int>(ivD, "atk");
                IV.Defence = SfsGet<int>(ivD, "def");
                IV.SpAttack = SfsGet<int>(ivD, "spa");
                IV.SpDefence = SfsGet<int>(ivD, "spd");
                IV.Speed = SfsGet<int>(ivD, "spe");
            }
            if (sfs.ContainsKey("ev") && sfs["ev"] is Dictionary<string, object> evD)
            {
                EV.Health = SfsGet<int>(evD, "hp");
                EV.Attack = SfsGet<int>(evD, "atk");
                EV.Defence = SfsGet<int>(evD, "def");
                EV.SpAttack = SfsGet<int>(evD, "spa");
                EV.SpDefence = SfsGet<int>(evD, "spd");
                EV.Speed = SfsGet<int>(evD, "spe");
            }

            Stats.Health = MaxHealth;

            ParseSfsMovesList(sfs);

            if (Id > 0 && Id < TypesManager.Instance.Type1.Length)
            {
                Type1 = TypesManager.Instance.Type1[Id];
                Type2 = TypesManager.Instance.Type2[Id];
            }
        }

        private static T SfsGet<T>(Dictionary<string, object> dict, string key)
        {
            if (!dict.ContainsKey(key) || dict[key] == null) return default;
            var raw = dict[key];
            try
            {
                if (typeof(T) == typeof(int))
                {
                    if (TryFlexibleInt(raw, out int iv))
                        return (T)(object)iv;
                    return default;
                }
                if (typeof(T) == typeof(bool))
                {
                    if (raw is bool b)
                        return (T)(object)b;
                    if (TryFlexibleInt(raw, out int bi))
                        return (T)(object)(bi != 0);
                }
                return (T)Convert.ChangeType(raw, typeof(T));
            }
            catch
            {
                return default;
            }
        }

        /// <summary>Parse int without throwing (avoids first-chance FormatException spam on IV/EV junk strings).</summary>
        private static bool TryFlexibleInt(object value, out int n)
        {
            n = 0;
            if (value == null) return false;
            try
            {
                if (value is string s)
                {
                    s = s.Replace(".", "").Replace(",", "").Trim();
                    return int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out n);
                }
                n = Convert.ToInt32(value, CultureInfo.InvariantCulture);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private void ParseSfsMovesList(Dictionary<string, object> sfs)
        {
            IList moveList = null;
            if (sfs.ContainsKey("ms") && sfs["ms"] is IList ms)
                moveList = ms;
            else if (sfs.ContainsKey("mvs") && sfs["mvs"] is IList mvs)
                moveList = mvs;
            else if (sfs.ContainsKey("mv") && sfs["mv"] is IList mv)
                moveList = mv;

            if (moveList == null)
                return;

            for (int i = 0; i < moveList.Count && i < 4; i++)
            {
                if (TryParseSfsMoveEntry(moveList[i], i, out var slotMove))
                    Moves[i] = slotMove;
            }

#if DEBUG
            int filled = 0;
            for (int j = 0; j < Moves.Length; j++)
                if (Moves[j] != null) filled++;
            if (moveList.Count > 0 && filled == 0)
            {
                var e0 = moveList.Count > 0 ? moveList[0] : null;
                string hint = e0 == null ? "null" : e0.GetType().Name;
                if (e0 is Dictionary<string, object> d0)
                    hint += " keys=[" + string.Join(",", d0.Keys) + "]";
                else if (e0 is IList a0)
                    hint += " alen=" + a0.Count;
                Console.WriteLine("[SFS2X] Moves not parsed (ms len=" + moveList.Count + ", first elem: " + hint + ")");
            }
#endif
        }

        /// <summary>Parses one slot: SFS object (dict) or compact array [moveId, pp, maxPp] / [moveName, pp].</summary>
        private static bool TryParseSfsMoveEntry(object entry, int slotIndex, out PokemonMove pokemonMove)
        {
            pokemonMove = null;
            if (entry == null)
                return false;
            if (entry is Dictionary<string, object> moveObj)
                return TryParseSfsMoveFromDict(moveObj, slotIndex, out pokemonMove);
            if (entry is IList list && list.Count > 0)
                return TryParseSfsMoveFromTuple(list, slotIndex, out pokemonMove);
            return false;
        }

        private static bool TryParseSfsMoveFromTuple(IList list, int slotIndex, out PokemonMove pokemonMove)
        {
            pokemonMove = null;
            int pp = 999;
            int maxPp = 999;
            object head = list[0];
            int ppField = 1;
            int maxPpField = 2;
            if (list.Count >= 2 &&
                TryConvertToNonNegativeInt(list[0], out int slotOrPrefix) && slotOrPrefix >= 0 && slotOrPrefix <= 3 &&
                TryConvertToPositiveInt(list[1], out int _))
            {
                head = list[1];
                ppField = 2;
                maxPpField = 3;
            }

            if (list.Count > ppField && TryConvertToNonNegativeInt(list[ppField], out int p1) && p1 > 0)
                pp = p1;
            if (list.Count > maxPpField && TryConvertToNonNegativeInt(list[maxPpField], out int p2) && p2 > 0)
                maxPp = p2;
            else
                maxPp = pp;

            if (UseSfsMoveDictionaryFirstParsing)
            {
                int? deferredUnknownId = null;
                if (TryConvertToPositiveInt(head, out int moveIdByNumber))
                {
                    if (IsMoveResolvedInDictionary(moveIdByNumber))
                    {
                        pokemonMove = new PokemonMove(slotIndex + 1, moveIdByNumber, pp, maxPp);
                        return true;
                    }
                    deferredUnknownId = moveIdByNumber;
                }

                var name = head?.ToString()?.Trim();
                if (!string.IsNullOrEmpty(name))
                {
                    int byName = MovesManager.Instance.GetMoveID(name);
                    if (byName > 0)
                    {
                        pokemonMove = new PokemonMove(slotIndex + 1, byName, pp, maxPp);
                        return true;
                    }
                }

                if (deferredUnknownId.HasValue)
                {
                    pokemonMove = new PokemonMove(slotIndex + 1, deferredUnknownId.Value, pp, maxPp);
                    return true;
                }

                return false;
            }

            if (TryConvertToPositiveInt(head, out int legacyId))
            {
                pokemonMove = new PokemonMove(slotIndex + 1, legacyId, pp, maxPp);
                return true;
            }

            var legacyName = head?.ToString()?.Trim();
            if (!string.IsNullOrEmpty(legacyName))
            {
                int byName = MovesManager.Instance.GetMoveID(legacyName);
                if (byName > 0)
                {
                    pokemonMove = new PokemonMove(slotIndex + 1, byName, pp, maxPp);
                    return true;
                }
            }

            return false;
        }

        private static bool IsMoveResolvedInDictionary(int moveId)
        {
            return moveId > 0 && MovesManager.Instance.GetMoveData(moveId) != null;
        }

        /// <summary>Server move objects may expose the display name under several keys (not only <c>sn</c>).</summary>
        private static readonly string[] SfsMoveNameHintKeys =
            { "sn", "n", "nm", "name", "moveName", "mname" };

        /// <summary>On current servers <c>sn</c> is often move slot 1–4, not the move name — ignore for name lookup.</summary>
        private static bool IsSfsSnMoveSlotIndex(object o)
        {
            if (o == null)
                return false;
            if (TryFlexiblePositiveInt(o, out int n) && n >= 1 && n <= 4)
                return true;
            if (o is string s && int.TryParse(s.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int x) &&
                x >= 1 && x <= 4)
                return true;
            return false;
        }

        private static bool TryGetSfsMoveNameString(Dictionary<string, object> moveObj, out object raw, out string trimmed)
        {
            raw = null;
            trimmed = null;
            foreach (var key in SfsMoveNameHintKeys)
            {
                if (!TryGetSfsField(moveObj, key, out var o) || o == null)
                    continue;
                if (string.Equals(key, "sn", StringComparison.OrdinalIgnoreCase) && IsSfsSnMoveSlotIndex(o))
                    continue;
                var s = o.ToString()?.Trim();
                if (string.IsNullOrEmpty(s) || s == "0")
                    continue;
                raw = o;
                trimmed = s;
                return true;
            }
            return false;
        }

        private static bool HasNonEmptyMoveNameHint(Dictionary<string, object> moveObj) =>
            TryGetSfsMoveNameString(moveObj, out _, out _);

        /// <summary>Team payloads often put slot index 1–4 in <c>mid</c>, which collides with early national move ids.</summary>
        private static bool IsEarlyNationalIdSlotCollision(int moveId) => moveId >= 1 && moveId <= 4;

        private static bool SkipMidRawAsNationalMoveId(Dictionary<string, object> moveObj, int numericFromMid) =>
            HasNonEmptyMoveNameHint(moveObj) && IsEarlyNationalIdSlotCollision(numericFromMid);

        private static bool SkipNameKeyNumericWhenAliasedMid(Dictionary<string, object> moveObj, object nameKey, object midRaw, int n) =>
            HasNonEmptyMoveNameHint(moveObj) && ReferenceEquals(nameKey, midRaw) && IsEarlyNationalIdSlotCollision(n);

        private static bool TryParseSfsMoveFromDict(Dictionary<string, object> moveObj, int slotIndex, out PokemonMove pokemonMove)
        {
            if (UseSfsMoveDictionaryFirstParsing)
                return TryParseSfsMoveFromDictDictionaryFirst(moveObj, slotIndex, out pokemonMove);
            return TryParseSfsMoveFromDictLegacy(moveObj, slotIndex, out pokemonMove);
        }

        /// <summary>Legacy: <c>mid</c> is usually move slug or id; <c>sn</c> may be slot 1–4 only (see logs).</summary>
        private static bool TryParseSfsMoveFromDictLegacy(Dictionary<string, object> moveObj, int slotIndex, out PokemonMove pokemonMove)
        {
            pokemonMove = null;
            int pp = ReadSfsMovePp(moveObj);
            int maxPp = ReadSfsMoveMaxPp(moveObj, pp);

            TryGetSfsField(moveObj, "mid", out var midRaw);

            if (midRaw != null)
            {
                var midStr = midRaw.ToString()?.Trim();
                if (!string.IsNullOrEmpty(midStr) && midStr != "0")
                {
                    if (TryFlexiblePositiveInt(midRaw, out int moveIdByNumber) &&
                        !SkipMidRawAsNationalMoveId(moveObj, moveIdByNumber))
                    {
                        pokemonMove = new PokemonMove(slotIndex + 1, moveIdByNumber, pp, maxPp);
                        return true;
                    }
                    if (!TryFlexiblePositiveInt(midRaw, out _))
                    {
                        int fromMidSlug = MovesManager.Instance.GetMoveID(midStr);
                        if (fromMidSlug > 0)
                        {
                            pokemonMove = new PokemonMove(slotIndex + 1, fromMidSlug, pp, maxPp);
                            return true;
                        }
                    }
                }
            }

            if (TryGetSfsMoveNameString(moveObj, out var hintRaw, out var hintTrimmed))
            {
                int fromHint = MovesManager.Instance.GetMoveID(hintTrimmed);
                if (fromHint > 0)
                {
                    pokemonMove = new PokemonMove(slotIndex + 1, fromHint, pp, maxPp);
                    return true;
                }
                if (TryFlexiblePositiveInt(hintRaw, out int hintAsMoveId))
                {
                    pokemonMove = new PokemonMove(slotIndex + 1, hintAsMoveId, pp, maxPp);
                    return true;
                }
            }

            object nameKey = null;
            if (TryGetSfsField(moveObj, "mn", out nameKey) && nameKey != null) { }
            else if (TryGetSfsField(moveObj, "id", out nameKey) && nameKey != null) { }
            else if (TryGetSfsField(moveObj, "m", out nameKey) && nameKey != null) { }
            else if (TryGetSfsField(moveObj, "moveId", out nameKey) && nameKey != null) { }
            else
                nameKey = midRaw;

            if (nameKey != null)
            {
                var name = nameKey.ToString()?.Trim();
                if (!string.IsNullOrEmpty(name) && name != "0")
                {
                    int moveIdByName = MovesManager.Instance.GetMoveID(name);
                    if (moveIdByName > 0)
                    {
                        pokemonMove = new PokemonMove(slotIndex + 1, moveIdByName, pp, maxPp);
                        return true;
                    }
                    if (TryFlexiblePositiveInt(nameKey, out int nameKeyAsId) &&
                        !SkipNameKeyNumericWhenAliasedMid(moveObj, nameKey, midRaw, nameKeyAsId))
                    {
                        pokemonMove = new PokemonMove(slotIndex + 1, nameKeyAsId, pp, maxPp);
                        return true;
                    }
                }
            }

            return false;
        }

        /// <summary>Dictionary-first: same field semantics as legacy; prefer resolved ids where possible.</summary>
        private static bool TryParseSfsMoveFromDictDictionaryFirst(Dictionary<string, object> moveObj, int slotIndex, out PokemonMove pokemonMove)
        {
            pokemonMove = null;
            int pp = ReadSfsMovePp(moveObj);
            int maxPp = ReadSfsMoveMaxPp(moveObj, pp);

            TryGetSfsField(moveObj, "mid", out var midRaw);

            if (midRaw != null)
            {
                var midStr = midRaw.ToString()?.Trim();
                if (!string.IsNullOrEmpty(midStr) && midStr != "0")
                {
                    if (TryFlexiblePositiveInt(midRaw, out int midNum) && !SkipMidRawAsNationalMoveId(moveObj, midNum))
                    {
                        if (IsMoveResolvedInDictionary(midNum))
                        {
                            pokemonMove = new PokemonMove(slotIndex + 1, midNum, pp, maxPp);
                            return true;
                        }
                    }
                    else if (!TryFlexiblePositiveInt(midRaw, out _))
                    {
                        int fromMidSlug = MovesManager.Instance.GetMoveID(midStr);
                        if (fromMidSlug > 0)
                        {
                            pokemonMove = new PokemonMove(slotIndex + 1, fromMidSlug, pp, maxPp);
                            return true;
                        }
                    }
                }
            }

            if (TryGetSfsMoveNameString(moveObj, out var hintRaw, out var hintTrimmed))
            {
                int fromHint = MovesManager.Instance.GetMoveID(hintTrimmed);
                if (fromHint > 0)
                {
                    pokemonMove = new PokemonMove(slotIndex + 1, fromHint, pp, maxPp);
                    return true;
                }
                if (TryFlexiblePositiveInt(hintRaw, out int hintResolved) && IsMoveResolvedInDictionary(hintResolved))
                {
                    pokemonMove = new PokemonMove(slotIndex + 1, hintResolved, pp, maxPp);
                    return true;
                }
            }

            object nameKey = null;
            if (TryGetSfsField(moveObj, "mn", out nameKey) && nameKey != null) { }
            else if (TryGetSfsField(moveObj, "id", out nameKey) && nameKey != null) { }
            else if (TryGetSfsField(moveObj, "m", out nameKey) && nameKey != null) { }
            else if (TryGetSfsField(moveObj, "moveId", out nameKey) && nameKey != null) { }
            else
                nameKey = midRaw;

            if (nameKey != null)
            {
                var name = nameKey.ToString()?.Trim();
                if (!string.IsNullOrEmpty(name) && name != "0")
                {
                    int moveIdByName = MovesManager.Instance.GetMoveID(name);
                    if (moveIdByName > 0)
                    {
                        pokemonMove = new PokemonMove(slotIndex + 1, moveIdByName, pp, maxPp);
                        return true;
                    }
                    if (TryFlexiblePositiveInt(nameKey, out int nameResolved) && IsMoveResolvedInDictionary(nameResolved) &&
                        !SkipNameKeyNumericWhenAliasedMid(moveObj, nameKey, midRaw, nameResolved))
                    {
                        pokemonMove = new PokemonMove(slotIndex + 1, nameResolved, pp, maxPp);
                        return true;
                    }
                }
            }

            if (midRaw != null && TryFlexiblePositiveInt(midRaw, out int midResolved) && IsMoveResolvedInDictionary(midResolved) &&
                !SkipMidRawAsNationalMoveId(moveObj, midResolved))
            {
                pokemonMove = new PokemonMove(slotIndex + 1, midResolved, pp, maxPp);
                return true;
            }

            if (midRaw != null && TryFlexiblePositiveInt(midRaw, out int midAny) && !SkipMidRawAsNationalMoveId(moveObj, midAny))
            {
                pokemonMove = new PokemonMove(slotIndex + 1, midAny, pp, maxPp);
                return true;
            }

            if (TryGetSfsMoveNameString(moveObj, out var hintRaw2, out _) &&
                TryFlexiblePositiveInt(hintRaw2, out int hintAny))
            {
                pokemonMove = new PokemonMove(slotIndex + 1, hintAny, pp, maxPp);
                return true;
            }

            if (nameKey != null)
            {
                var name = nameKey.ToString()?.Trim();
                if (!string.IsNullOrEmpty(name) && name != "0" &&
                    TryFlexiblePositiveInt(nameKey, out int nameAny) &&
                    !SkipNameKeyNumericWhenAliasedMid(moveObj, nameKey, midRaw, nameAny))
                {
                    pokemonMove = new PokemonMove(slotIndex + 1, nameAny, pp, maxPp);
                    return true;
                }
            }

            return false;
        }

        private static bool TryFlexiblePositiveInt(object value, out int n)
        {
            n = 0;
            return TryFlexibleInt(value, out n) && n > 0;
        }

        private static bool TryConvertToPositiveInt(object value, out int n)
        {
            return TryFlexiblePositiveInt(value, out n);
        }

        private static bool TryConvertToNonNegativeInt(object value, out int n)
        {
            n = 0;
            return TryFlexibleInt(value, out n) && n >= 0;
        }

        private static bool TryGetSfsField(Dictionary<string, object> d, string key, out object val)
        {
            val = null;
            if (d == null) return false;
            if (d.TryGetValue(key, out val) && val != null) return true;
            foreach (var kv in d)
            {
                if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase) && kv.Value != null)
                {
                    val = kv.Value;
                    return true;
                }
            }
            return false;
        }

        private static int ReadSfsMovePp(Dictionary<string, object> moveObj)
        {
            if (TryGetSfsField(moveObj, "pp", out var ppObj) && TryConvertToNonNegativeInt(ppObj, out int pp) && pp > 0)
                return pp;
            if (TryGetSfsField(moveObj, "cpp", out var cppObj) && TryConvertToNonNegativeInt(cppObj, out int cpp) && cpp > 0)
                return cpp;
            if (TryGetSfsField(moveObj, "c", out var cObj) && TryConvertToNonNegativeInt(cObj, out int c) && c > 0)
                return c;
            return 999;
        }

        private static int ReadSfsMoveMaxPp(Dictionary<string, object> moveObj, int currentPp)
        {
            if (TryGetSfsField(moveObj, "mpp", out var mppObj) && TryConvertToNonNegativeInt(mppObj, out int mpp) && mpp > 0)
                return mpp;
            if (TryGetSfsField(moveObj, "maxpp", out var maxppObj) && TryConvertToNonNegativeInt(maxppObj, out int maxpp) && maxpp > 0)
                return maxpp;
            return currentPp > 0 ? currentPp : 999;
        }

        public string[] GetMoveNames() => Moves.Where(m => m != null && m.Id > 0).Select(m => m.Name).ToArray();
    }
}
