using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace PBOProtocol
{
    /// <summary>
    /// Builds raw wire-format packets for outgoing PBO bot messages.
    ///
    /// Wire format (confirmed from game bytecode + inspector capture):
    ///   [4-byte big-endian int = body length][0x00 0x01 version prefix][protobuf bytes]
    ///
    /// Direction wire constants (JVM names align with on-screen directions, live PBO 2026):
    ///   DIR_LEFT  = 1 = wire 1 = game LEFT
    ///   DIR_RIGHT = 2 = wire 2 = game RIGHT
    ///   DIR_UP    = 3 = wire 3 = game UP
    ///   DIR_DOWN  = 4 = wire 4 = game DOWN
    ///
    /// Ported from Java com.pbo.bot.ProtoBuilder.
    /// </summary>
    public static class ProtoBuilder
    {
        // ── Direction enum (NetworkMessage.Direction) ─────────────────────────
        /// <summary>Wire value 1 → game LEFT</summary>
        public const int DirLeft  = 1;
        /// <summary>Wire value 2 → game RIGHT</summary>
        public const int DirRight = 2;
        /// <summary>Wire value 3 → game UP</summary>
        public const int DirUp    = 3;
        /// <summary>Wire value 4 → game DOWN</summary>
        public const int DirDown  = 4;

        // ── MoveType enum (NetworkMessage.MoveType) ───────────────────────────
        public const int MoveAttack      = 1;
        public const int MoveSwitch      = 2;
        public const int MoveFaintSwitch = 3;
        /// <summary><c>MoveType.ITEM</c> — on wire, battle move field 2 is the <b>item id</b> (e.g. 286 Poké Ball), not a UI slot index.</summary>
        public const int MoveItem        = 5;
        public const int MoveRun         = 6;
        /// <summary><c>MoveType.LEAD_SELECTION</c> — team-preview / “ready” style ack; real client may send after <c>WildBattleInitMessage.shouldConfirmBattleActions</c>.</summary>
        public const int MoveLeadSelection = 7;

        // ── Outgoing message type IDs ─────────────────────────────────────────
        public const int TypeLogin             = 1;
        /// <summary><c>Reg_Mes</c> — <c>NetworkMessage.registerMessage</c> (outer field <see cref="FieldRegisterMessage"/>).</summary>
        public const int TypeRegister          = 2;
        public const int TypeMovement          = 5;
        public const int TypeBatMov            = 6;
        public const int TypeMapLoadComp       = 44;  // client → server after map assets loaded
        public const int TypeAckMapLoading     = 45;  // client → server acknowledging map switch
        public const int TypeYesNoResp         = 126; // client → server: yes/no answer
        public const int TypeBattleDialogClose = 450; // client → server: dismiss battle dialog
        public const int TypeNpcBattleOverAck  = 452; // client → server: ack NPC battle end
        public const int TypeClientUpdateResp  = 68;  // client → server: client update response
        /// <summary><c>Move_Learn_Req_Mess</c> — client learn <b>choice</b> is also wire type <b>65</b> with nested field <b>67</b> (inspector: <c>untitled/logs/pbo-inspector-*.log</c>); server echoes <c>Move_Learn_Req_Acc_Mess</c> <b>66</b> / nested <b>68</b>.</summary>
        public const int TypeMoveLearnReq      = 65;
        /// <summary><c>Move_Learn_Req_Acc_Mess</c> — server → client confirmation (nested field 68); not used for outgoing client accept.</summary>
        public const int TypeMoveLearnReqAcc   = 66;
        /// <summary><c>Poke_Evo_Req_Mess</c> — client confirms evolution after <c>EvolutionPossibleMess</c> (39); nested field 66.</summary>
        public const int TypePokeEvoReq        = 64;
        public const int TypeIgnoreMovLearn    = 459; // client → server: skip move learning
        /// <summary><c>Hold_Item_Cha_Req_Mess</c> — equip bag item onto party Pokémon (nested field 158).</summary>
        public const int TypeHoldItemChangeRequest = 158;
        /// <summary><c>Hold_Item_Rem_Req_Mess</c> — return held item to bag (nested field 160).</summary>
        public const int TypeHoldItemRemovalRequest = 160;

        /// <summary><c>PartyPokeSwapRequestMess</c> — swap two party members by <c>OurPokemonMessage</c> database ids (nested field 343).</summary>
        public const int TypePartyPokeSwapRequest = 380;
        public const int TypeTradeAction       = 115; // post-login handshake (real client)
        public const int TypeChatSubscribe     = 117; // subscribe default "direct" channel (real client)
        /// <summary><c>Bag_Item_Use_mess</c> — use a bag item in the overworld (proto: nested <c>bagItemUseReqMessage</c> on field 130).</summary>
        public const int TypeBagItemUse        = 128;

        /// <summary><c>NetworkMessage.holdItemChangeRequestMessage</c> (proto field 158).</summary>
        public const int FieldHoldItemChangeRequest = 158;
        /// <summary><c>NetworkMessage.holdItemRemovalRequestMessage</c> (proto field 160).</summary>
        public const int FieldHoldItemRemovalRequest = 160;

        /// <summary><c>NetworkMessage.partyPokeSwapRequestMessage</c> (proto field 343).</summary>
        public const int FieldPartyPokeSwapRequest = 343;
        /// <summary><c>NetworkMessage.registerMessage</c> (proto field 3) on C→S type <see cref="TypeRegister"/>.</summary>
        public const int FieldRegisterMessage = 3;
        /// <summary>Nested <c>BagItemUseReqMessage</c> on outgoing type <see cref="TypeBagItemUse"/> (field 130; inner fields 1=itemId, 5=itemUseSource=2).</summary>
        public const int FieldBagItemUseNested = 130;

        /// <summary>First byte pair after TCP length = protobuf field 0 (wire version): 1 = v1, 2 = v2-style payloads.</summary>
        public const int WireVersionV1 = 1;
        public const int WireVersionV2 = 2;

        /// <summary><c>LoginMessage.client_version</c> (field 3). Must match current game client (<c>game_source_win/.../assets/server.properties</c> <c>version=</c>) or the server may reject login as an old client.</summary>
        public const string PboClientVersion = "2.5.2";

        // ── Public packet builders ────────────────────────────────────────────

        /// <summary>
        /// Stable pseudo-MAC for <see cref="BuildLoginPacket"/> field 4 (<c>LoginMessage.macAddress</c>).
        /// Derived from SHA-256(username + salt) so each account gets a distinct value without storing MACs on disk.
        /// First octet is forced unicast (clears multicast bit) for plausible wire format.
        /// </summary>
        public static string DeriveMacAddressForUsername(string username)
        {
            string u = username == null ? string.Empty : username.Trim();
            if (u.Length == 0)
                return "00:00:00:00:00:00";

            byte[] hash;
            using (var sha = SHA256.Create())
                hash = sha.ComputeHash(Encoding.UTF8.GetBytes(u + "\nPBO-bot/login-mac/v1"));

            // Unicast: least significant bit of first octet must be 0 (IEEE MAC)
            byte b0 = (byte)(hash[0] & 0xFE);
            return string.Format(CultureInfo.InvariantCulture, "{0:X2}:{1:X2}:{2:X2}:{3:X2}:{4:X2}:{5:X2}",
                b0, hash[1], hash[2], hash[3], hash[4], hash[5]);
        }

        /// <summary>Login packet. Includes client version, platform, locale, and per-username <see cref="DeriveMacAddressForUsername"/> MAC.</summary>
        public static byte[] BuildLoginPacket(string username, string password)
        {
            string mac = DeriveMacAddressForUsername(username);
            byte[] loginMsg = Concat(
                StringField(1,  username),
                StringField(2,  password),
                StringField(3,  PboClientVersion),
                StringField(4,  mac),
                StringField(5,  "Windows"),
                StringField(6,  "Windows 10"),
                VarintField(7,  0),
                StringField(8,  "{}"),
                StringField(10, "en")
            );
            byte[] proto = Concat(
                VarintField(1, TypeLogin),
                LenDelimField(2, loginMsg)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Account registration (<c>Reg_Mes</c> / type <see cref="TypeRegister"/>).
        /// Outer: field 1 = type 2, field <see cref="FieldRegisterMessage"/> = nested <c>RegisterMessage</c>
        /// (username, password, email, gender, <c>SpriteSelectionMessage</c>).
        /// </summary>
        public static byte[] BuildRegisterPacket(
            string userName,
            string password,
            string emailAddress,
            int gender,
            int skin,
            int eyes,
            int hair,
            int shirt,
            int pants,
            int shoe)
        {
            if (gender < 0) gender = 0;
            if (skin < 0) skin = 0;
            if (eyes < 0) eyes = 0;
            if (hair < 0) hair = 0;
            if (shirt < 0) shirt = 0;
            if (pants < 0) pants = 0;
            if (shoe < 0) shoe = 0;

            byte[] sprite = Concat(
                VarintField(1, skin),
                VarintField(2, eyes),
                VarintField(3, hair),
                VarintField(4, shirt),
                VarintField(5, pants),
                VarintField(6, shoe));

            byte[] registerMsg = Concat(
                StringField(1, userName ?? string.Empty),
                StringField(2, password ?? string.Empty),
                StringField(3, emailAddress ?? string.Empty),
                VarintField(4, gender),
                LenDelimField(5, sprite));

            byte[] proto = Concat(
                VarintField(1, TypeRegister),
                LenDelimField(FieldRegisterMessage, registerMsg));
            return WrapPacket(proto);
        }

        /// <summary>
        /// Overworld bag use (<c>Bag_Item_Use_mess</c> / type <see cref="TypeBagItemUse"/>). Not for in-battle / Showdown V2 item turns.
        /// Matches inspector hex <c>08 80 01 92 08 04 08 6B 28 02</c> for Escape Rope (catalog id 107).
        /// </summary>
        /// <param name="innerField5">Inner varint field 5; live capture uses <c>2</c>.</param>
        public static byte[] BuildBagItemUsePacket(int itemId, int innerField5 = 2)
        {
            if (itemId < 0) itemId = 0;
            if (innerField5 < 0) innerField5 = 0;
            byte[] inner = Concat(
                VarintField(1, itemId),
                VarintField(5, innerField5));
            byte[] proto = Concat(
                VarintField(1, TypeBagItemUse),
                LenDelimField(FieldBagItemUseNested, inner));
            return WrapPacket(proto);
        }

        /// <summary>
        /// Minimal movement (direction in nested field 6). <b>Two</b> identical minimals when changing direction from a previously sent wire; <b>one</b> on the first minimal after cadence reset and <b>one</b> per step while holding the same direction (see <c>GameClient.SendMovementPackets</c>). Extended map+sync steps use <see cref="BuildMovementPacketWithMapContext"/> alone (no trailing minimal — see inspector captures).
        /// </summary>
        public static byte[] BuildMovementPacket(int direction)
        {
            byte[] movMsg = VarintField(1, direction);
            byte[] proto  = Concat(
                VarintField(1, TypeMovement),
                LenDelimField(6, movMsg)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Movement with map/door context (matches inspector: sync + fields 5–6 / mapId).
        /// Use when stepping into a warp with a known destination <paramref name="mapId"/>.
        /// </summary>
        public static byte[] BuildMovementPacketWithMapContext(int direction, int mapId)
        {
            byte[] movMsg = Concat(
                VarintField(1, direction),
                VarintField(2, 1), // sync = true
                VarintField(5, 1),
                VarintField(6, mapId)
            );
            byte[] proto = Concat(
                VarintField(1, TypeMovement),
                LenDelimField(6, movMsg)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// NPC / dialog interaction tap: inner <c>MovementMessage</c> with direction plus fields 4–5 = 1 (inspector: C→S type 5 before S→C 125 on map 503 access).
        /// Does not include map id on field 6 — different from <see cref="BuildMovementPacketWithMapContext"/>.
        /// </summary>
        public static byte[] BuildMovementPacketNpcInteractionTap(int directionWire)
        {
            byte[] movMsg = Concat(
                VarintField(1, directionWire),
                VarintField(4, 1),
                VarintField(5, 1)
            );
            byte[] proto = Concat(
                VarintField(1, TypeMovement),
                LenDelimField(6, movMsg)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Post-login handshake (wire v2). Field 99 nested payload matches real client capture.
        /// Inner field 1 = Unix milliseconds at send time.
        /// </summary>
        public static byte[] BuildPostLoginTradeHandshakePacket(long unixTimeMs)
        {
            byte[] inner = Concat(
                VarintField(1, unixTimeMs),
                VarintField(2, 0),
                VarintField(3, 1)
            );
            byte[] proto = Concat(
                VarintField(1, TypeTradeAction),
                LenDelimField(99, inner)
            );
            return WrapPacket(proto, WireVersionV2);
        }

        /// <summary>
        /// Subscribe to default chat route "direct" (wire v2). Matches inspector hex for type 117.
        /// </summary>
        public static byte[] BuildChatDirectSubscribePacket()
        {
            const int channelKind = 286; // from capture; likely client channel tab / routing id
            byte[] inner = Concat(
                VarintField(1, channelKind),
                VarintField(2, 0),
                VarintField(3, channelKind),
                StringField(4, "direct")
            );
            byte[] proto = Concat(
                VarintField(1, TypeChatSubscribe),
                LenDelimField(21, inner)
            );
            return WrapPacket(proto, WireVersionV2);
        }

        /// <summary>Attack the wild/NPC Pokemon using slot <paramref name="slot"/> (1-based).</summary>
        public static byte[] BuildAttackPacket(int slot)
            => BuildBattleMovePacket(MoveAttack, slot);

        /// <summary>Switch after a faint to slot <paramref name="slot"/> (1-based).</summary>
        public static byte[] BuildFaintSwitchPacket(int slot)
            => BuildBattleMovePacket(MoveFaintSwitch, slot);

        /// <summary>Attempt to run from battle.</summary>
        public static byte[] BuildRunPacket()
            => BuildBattleMovePacket(MoveRun, 0);

        /// <summary>
        /// <c>Bat_Mov_Mes</c> with <see cref="MoveLeadSelection"/> — used when the server sets <c>shouldConfirmBattleActions</c> on wild init so turns can proceed (same nested shape as attack).
        /// </summary>
        public static byte[] BuildBattleLeadSelectionPacket(int partySlotOrId)
            => BuildBattleMovePacket(MoveLeadSelection, partySlotOrId < 0 ? 0 : partySlotOrId);

        /// <summary><c>Bat_Mov_Mes</c> with <see cref="MoveItem"/> — field 2 = <paramref name="itemId"/> (server catalog id); field 3 = 0 per real client captures.</summary>
        public static byte[] BuildBattleItemPacket(int itemId)
        {
            if (itemId < 0) itemId = 0;
            byte[] bmmsg = Concat(
                VarintField(1, MoveItem),
                VarintField(2, itemId),
                VarintField(3, 0)
            );
            byte[] proto = Concat(
                VarintField(1, TypeBatMov),
                LenDelimField(7, bmmsg)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Yes/No response to an NPC question (e.g. nurse heal offer).
        /// <paramref name="npcId"/> and <paramref name="npcMapId"/> come from the incoming
        /// YesNoQuestionMessage (type 125).
        /// </summary>
        public static byte[] BuildYesNoResponsePacket(bool yes, int npcId, int npcMapId)
        {
            byte[] respMsg = Concat(
                BoolField(1, yes),
                VarintField(2, npcId),
                VarintField(3, npcMapId)
            );
            byte[] proto = Concat(
                VarintField(1, TypeYesNoResp),
                LenDelimField(128, respMsg)
            );
            return WrapPacket(proto);
        }

        /// <summary>Dismiss the post-wild-battle dialog (required after Batt_Vic_Mess).</summary>
        public static byte[] BuildBattleDialogClosedPacket()
            => WrapPacket(VarintField(1, TypeBattleDialogClose));

        /// <summary>Acknowledge end of NPC trainer battle.</summary>
        public static byte[] BuildNpcBattleOverAckPacket()
            => WrapPacket(VarintField(1, TypeNpcBattleOverAck));

        /// <summary>
        /// Tell the server we don't need a client update (sent in response to
        /// ClientUpdateRequestMessage). Set <paramref name="needsUpdate"/> to false normally.
        /// </summary>
        public static byte[] BuildClientUpdateResponsePacket(bool needsUpdate)
        {
            byte[] msg   = BoolField(2, needsUpdate);
            byte[] proto = Concat(
                VarintField(1, TypeClientUpdateResp),
                LenDelimField(70, msg)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Real PBO client learn confirmation: <c>Move_Learn_Req_Mess</c> (<b>65</b>) with nested <c>MoveLearnRequestMessage</c> (field <b>67</b>) —
        /// move name, party index, target slot (<b>wire 0..3</b>, where 0 = first move), <c>moveBankUpdateAction</c>.
        /// Server replies with S→C <b>66</b> / nested <b>68</b> containing <c>PokemonMoveMessage</c>.
        /// Inspector: same payload is sent after <c>Lev_Up</c> field 5 lists a move — often <b>without</b> a prior S→C 65 (<c>untitled/logs/pbo-inspector-20260330_092630.log</c> Taunt / Flame Wheel), and also in reply to compact S→C 65.
        /// </summary>
        public static byte[] BuildMoveLearnClientChoicePacket(string moveName, int partyNum, int targetMoveSlotNum, int moveBankUpdateAction)
        {
            if (string.IsNullOrEmpty(moveName))
                return null;
            partyNum = partyNum < 0 ? 0 : partyNum;
            // Accept both historical bot input (1..4) and real wire slot (0..3).
            int slot;
            if (targetMoveSlotNum >= 1 && targetMoveSlotNum <= 4)
                slot = targetMoveSlotNum - 1;
            else if (targetMoveSlotNum < 0)
                slot = 0;
            else if (targetMoveSlotNum > 3)
                slot = 3;
            else
                slot = targetMoveSlotNum;
            if (moveBankUpdateAction < 0)
                moveBankUpdateAction = 4; // MOVE_BANK_LEVEL_ZERO_NO_SLOTS — matches compact S→C 65 when action omitted
            byte[] inner = Concat(
                StringField(1, moveName.Trim()),
                VarintField(2, partyNum),
                VarintField(3, slot),
                VarintField(4, moveBankUpdateAction)
            );
            byte[] proto = Concat(
                VarintField(1, TypeMoveLearnReq),
                LenDelimField(67, inner)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Confirm evolution for the party slot (answer to <c>EvolutionPossibleMess</c> / server flow capturing reference clients).
        /// </summary>
        public static byte[] BuildPokemonEvolveRequestPacket(int partyNum)
        {
            if (partyNum < 0) partyNum = 0;
            byte[] inner = VarintField(1, partyNum);
            byte[] proto = Concat(
                VarintField(1, TypePokeEvoReq),
                LenDelimField(66, inner)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Ignore/reject a move learning request (sent in response to Move_Learn_Req_Mess).
        /// </summary>
        public static byte[] BuildIgnoreMoveLearnPacket(long pokemonId, string moveName, int moveBankAction)
        {
            byte[] msg = Concat(
                VarintField(1, pokemonId),
                StringField(2, moveName ?? ""),
                VarintField(3, moveBankAction)
            );
            byte[] proto = Concat(
                VarintField(1, TypeIgnoreMovLearn),
                LenDelimField(413, msg)
            );
            return WrapPacket(proto);
        }

        /// <summary>
        /// Tell the server that the map has finished loading.
        /// Sent immediately after receiving Swit_Map_Mess (type 31).
        /// Only Map_Load_Comp_Mess (type 44) should be sent — type 45 is server → client only.
        /// </summary>
        /// <summary>
        /// Swap party order: <c>PartyPokeSwapRequestMessage</c> — <paramref name="poke1DatabaseId"/> and <paramref name="poke2DatabaseId"/>
        /// are the two <c>OurPokemonMessage</c> ids (same order as in-game party swap UI / inspector captures).
        /// </summary>
        public static byte[] BuildPartyPokeSwapPacket(long poke1DatabaseId, long poke2DatabaseId)
        {
            if (poke1DatabaseId <= 0 || poke2DatabaseId <= 0 || poke1DatabaseId == poke2DatabaseId)
                return null;
            byte[] inner = Concat(
                VarintField(1, poke1DatabaseId),
                VarintField(2, poke2DatabaseId));
            byte[] proto = Concat(
                VarintField(1, TypePartyPokeSwapRequest),
                LenDelimField(FieldPartyPokeSwapRequest, inner));
            return WrapPacket(proto);
        }

        /// <summary><c>HoldItemChangeRequestMessage</c> — bag <paramref name="itemId"/> onto <paramref name="pokemonDatabaseId"/>.</summary>
        public static byte[] BuildHoldItemChangeRequestPacket(int itemId, long pokemonDatabaseId)
        {
            if (itemId <= 0 || pokemonDatabaseId <= 0)
                return null;
            byte[] inner = Concat(
                VarintField(1, itemId),
                VarintField(2, pokemonDatabaseId));
            byte[] proto = Concat(
                VarintField(1, TypeHoldItemChangeRequest),
                LenDelimField(FieldHoldItemChangeRequest, inner));
            return WrapPacket(proto);
        }

        /// <summary><c>HoldItemRemovalRequestMessage</c> — remove held item from party Pokémon (returns to bag).</summary>
        public static byte[] BuildHoldItemRemovalRequestPacket(long pokemonDatabaseId)
        {
            if (pokemonDatabaseId <= 0)
                return null;
            byte[] inner = VarintField(1, pokemonDatabaseId);
            byte[] proto = Concat(
                VarintField(1, TypeHoldItemRemovalRequest),
                LenDelimField(FieldHoldItemRemovalRequest, inner));
            return WrapPacket(proto);
        }

        public static byte[] BuildMapLoadCompletePacket()
        {
            byte[] msg   = VarintField(1, 0); // movementIdNum = 0
            byte[] proto = Concat(
                VarintField(1, TypeMapLoadComp),
                LenDelimField(45, msg)
            );
            return WrapPacket(proto);
        }

        // ── Showdown Battle V2 ────────────────────────────────────────────────

        /// <summary>
        /// C→S type 150 (V2) <c>ShowdownBattleMessage.ActionResponseMessage</c> — answer an ACTION_REQUEST from the server.
        ///
        /// Wire shape (V2 <c>00 02</c> prefix):
        ///   NetworkMessage.type = 150 (field 1)
        ///   NetworkMessage.showdownBattleMessage (field 130) →
        ///     ShowdownBattleMessage.type = ACTION_RESPONSE (3) (field 1)
        ///     ShowdownBattleMessage.actionResponseMessage (field 4) →
        ///       ActionResponseMessage.battleId (field 1)
        ///       ActionResponseMessage.actions (field 2, repeated) →
        ///         SdSlotAction.slot (field 1 = raw <paramref name="slotRefBytes"/> from the request)
        ///         SdSlotAction.moveAction (field 2) → SdMoveAction.moveId (field 1)
        ///
        /// <paramref name="actions"/>: one entry per <c>SdSlotActionRequest</c> received; each carries the raw slot
        /// reference bytes (copy from the request). For <c>gen9pbowildbattle</c>, <c>GameClient.AdaptGen9PboWildBattleWireMoveIds</c>
        /// supplies a <b>0-based</b> move slot (0 = first offered <c>SdMoveOption</c>); other Showdown formats may pass through logical ids unchanged.
        /// </summary>
        public static byte[] BuildSdActionResponsePacket(
            long battleId,
            List<(byte[] SlotRef, int MoveId)> actions)
        {
            // Encode each SdSlotAction: slot (field 1 = raw slotRef) + moveAction (field 2)
            var actionParts = new List<byte[]>();
            foreach (var (slotRef, moveId) in actions)
            {
                byte[] moveAction = VarintField(1, moveId);                  // SdMoveAction.moveId
                byte[] slotAction = Concat(
                    LenDelimField(1, slotRef),                               // SdSlotAction.slot
                    LenDelimField(2, moveAction));                           // SdSlotAction.moveAction
                actionParts.Add(LenDelimField(2, slotAction));              // ActionResponseMessage.actions
            }

            // ActionResponseMessage: battleId (field 1) + repeated actions (field 2)
            var respParts = new List<byte[]> { VarintField(1, battleId) };
            respParts.AddRange(actionParts);
            byte[] actionResponseMsg = Concat(respParts.ToArray());

            // ShowdownBattleMessage: type=ACTION_RESPONSE(3) (field 1) + actionResponseMessage (field 4)
            byte[] showdownMsg = Concat(
                VarintField(1, 3),                                           // ShowdownBattleMessage.type = ACTION_RESPONSE
                LenDelimField(4, actionResponseMsg));                        // ShowdownBattleMessage.actionResponseMessage

            // Outer NetworkMessage: type=150 (field 1) + showdownBattleMessage (field 130)
            byte[] proto = Concat(
                VarintField(1, TypeShowdownBattle),
                LenDelimField(FieldShowdownBattleMessage, showdownMsg));

            return WrapPacket(proto, WireVersionV2);
        }

        /// <summary>
        /// C→S type 150 V2 <c>ACTION_RESPONSE</c> using <c>SdSlotAction.itemAction</c> (protobuf field <b>5</b>) — required for bag balls in
        /// <c>gen9pbowildbattle</c>; legacy <c>Bat_Mov</c> type 6 <see cref="MoveItem"/> is ignored by the V2 server.
        /// Inner: <c>SdItemAction.itemId</c> field 1 (e.g. 286 Poké Ball).
        /// </summary>
        public static byte[] BuildSdItemActionResponsePacket(
            long battleId,
            List<(byte[] SlotRef, int ItemId)> actions)
        {
            var actionParts = new List<byte[]>();
            foreach (var (slotRef, itemId) in actions)
            {
                byte[] sr = slotRef == null ? new byte[0] : slotRef;
                byte[] itemInner = VarintField(1, itemId);                  // SdItemAction.itemId
                byte[] slotAction = Concat(
                    LenDelimField(1, sr),                                    // SdSlotAction.slot
                    LenDelimField(5, itemInner));                            // SdSlotAction.itemAction (field 5)
                actionParts.Add(LenDelimField(2, slotAction));              // ActionResponseMessage.actions
            }

            var respParts = new List<byte[]> { VarintField(1, battleId) };
            respParts.AddRange(actionParts);
            byte[] actionResponseMsg = Concat(respParts.ToArray());

            byte[] showdownMsg = Concat(
                VarintField(1, 3),
                LenDelimField(4, actionResponseMsg));

            byte[] proto = Concat(
                VarintField(1, TypeShowdownBattle),
                LenDelimField(FieldShowdownBattleMessage, showdownMsg));

            return WrapPacket(proto, WireVersionV2);
        }

        /// <summary>
        /// Inner <c>ShowdownBattleMessage</c> bytes: <c>type = ACTION_REQUEST (2)</c>, <c>actionRequestMessage</c> field 3.
        /// Used to re-parse <c>BattleReconnectMessage.pendingAction</c> through the same path as a normal S→C INIT+ACTION flow.
        /// </summary>
        public static byte[] BuildShowdownBattleInnerActionRequestEnvelope(byte[] actionRequestMessage)
        {
            if (actionRequestMessage == null)
                actionRequestMessage = new byte[0];
            return Concat(
                VarintField(1, 2),
                LenDelimField(3, actionRequestMessage));
        }

        /// <summary>
        /// C→S type 150 (V2) <c>ShowdownBattleMessage.ActionResponseMessage</c> — answer a force-switch ACTION_REQUEST
        /// (where <c>SdSlotActionRequest.isForcedSwitch = 1</c>, i.e. the active Pokémon has fainted).
        ///
        /// Differs from <see cref="BuildSdActionResponsePacket"/> only in the <c>SdSlotAction</c> inner field:
        ///   field 2 = moveAction  (used for normal move turns)
        ///   field 3 = switchAction (used for force-switch turns) ← this method
        ///
        /// Wire shape (V2 <c>00 02</c> prefix):
        ///   NetworkMessage.type = 150 (field 1)
        ///   NetworkMessage.showdownBattleMessage (field 130) →
        ///     ShowdownBattleMessage.type = ACTION_RESPONSE (3) (field 1)
        ///     ShowdownBattleMessage.actionResponseMessage (field 4) →
        ///       ActionResponseMessage.battleId (field 1)
        ///       ActionResponseMessage.actions (field 2, repeated) →
        ///         SdSlotAction.slot (field 1 = raw <paramref name="actions"/> SlotRef from the request)
        ///         SdSlotAction.switchAction (field 3) → SdSwitchAction.partyIndex (field 1 = 0-based party list index;
        ///         Java protobuf API: <c>setPartyIndex</c> — same wire as “slot index” in older notes).
        ///
        /// Confirmed from inspector capture: real client sent
        ///   <c>08 EC CB 0C 12 0A 0A 04 08 00 10 00 1A 02 08 01</c>
        ///   where <c>1A 02 08 01</c> = field 3 (switchAction) len=2 → field 1 (partyIndex) = 1.
        /// </summary>
        public static byte[] BuildSdSwitchActionResponsePacket(
            long battleId,
            List<(byte[] SlotRef, int SwitchSlot)> actions)
        {
            var actionParts = new List<byte[]>();
            foreach (var (slotRef, switchSlot) in actions)
            {
                byte[] switchAction = VarintField(1, switchSlot);            // SdSwitchAction.partyIndex (0-based)
                byte[] slotAction = Concat(
                    LenDelimField(1, slotRef),                               // SdSlotAction.slot  (raw ref from request)
                    LenDelimField(3, switchAction));                         // SdSlotAction.switchAction (field 3, not 2)
                actionParts.Add(LenDelimField(2, slotAction));              // ActionResponseMessage.actions
            }

            var respParts = new List<byte[]> { VarintField(1, battleId) };
            respParts.AddRange(actionParts);
            byte[] actionResponseMsg = Concat(respParts.ToArray());

            byte[] showdownMsg = Concat(
                VarintField(1, 3),                                           // ShowdownBattleMessage.type = ACTION_RESPONSE
                LenDelimField(4, actionResponseMsg));                        // ShowdownBattleMessage.actionResponseMessage

            byte[] proto = Concat(
                VarintField(1, TypeShowdownBattle),
                LenDelimField(FieldShowdownBattleMessage, showdownMsg));

            return WrapPacket(proto, WireVersionV2);
        }

        /// <summary>Type ID shared by V1 <c>Act_Que_Rem_Mess</c> and V2 <c>ShowdownBattleMess</c> — wire type 150 in both protocols.</summary>
        public const int TypeShowdownBattle = 150;

        /// <summary>
        /// Outer <c>NetworkMessage</c> field number that carries the <c>ShowdownBattleMessage</c> sub-message in the V2 protocol.
        /// Confirmed from <c>NetworkProtocolV2.proto</c> in <c>game_source_win/pbo-windows/pbo.jar</c>.
        /// </summary>
        public const int FieldShowdownBattleMessage = 130;

        // ── Wire framing ──────────────────────────────────────────────────────

        /// <summary>
        /// Wraps protobuf bytes in the full TCP wire frame:
        ///   [4-byte big-endian int = body length] [field 0 varint = wire version] [protobuf bytes]
        /// Version 1 = 0x00 0x01 (same as historical "prefix"); version 2 = 0x00 0x02 for V2-style messages.
        /// </summary>
        public static byte[] WrapPacket(byte[] protoBody, int wireVersionMinor = WireVersionV1)
        {
            if (wireVersionMinor < 0 || wireVersionMinor > 255)
                wireVersionMinor = WireVersionV1;

            int totalBodyLen = 2 + protoBody.Length; // version byte pair + proto
            var packet = new byte[4 + totalBodyLen];
            packet[0] = (byte)(totalBodyLen >> 24);
            packet[1] = (byte)(totalBodyLen >> 16);
            packet[2] = (byte)(totalBodyLen >>  8);
            packet[3] = (byte) totalBodyLen;
            packet[4] = 0x00;
            packet[5] = (byte)wireVersionMinor;
            Array.Copy(protoBody, 0, packet, 6, protoBody.Length);
            return packet;
        }

        // ── Protobuf encoding primitives ──────────────────────────────────────

        public static byte[] VarintField(int fieldNum, long value)
            => Concat(EncodeVarint((long)fieldNum << 3), EncodeVarint(value)); // wire type 0

        public static byte[] BoolField(int fieldNum, bool value)
            => VarintField(fieldNum, value ? 1L : 0L);

        public static byte[] StringField(int fieldNum, string value)
            => LenDelimField(fieldNum, Encoding.UTF8.GetBytes(value ?? ""));

        public static byte[] LenDelimField(int fieldNum, byte[] value)
        {
            long tag = ((long)fieldNum << 3) | 2L; // wire type 2
            return Concat(EncodeVarint(tag), EncodeVarint(value.Length), value);
        }

        public static byte[] EncodeVarint(long value)
        {
            var buf = new byte[10];
            int i   = 0;
            do
            {
                if ((value & ~0x7FL) == 0) { buf[i++] = (byte)value; break; }
                buf[i++] = (byte)((value & 0x7F) | 0x80);
                value = (long)((ulong)value >> 7);
            } while (true);
            var result = new byte[i];
            Array.Copy(buf, result, i);
            return result;
        }

        public static byte[] Concat(params byte[][] arrays)
        {
            int total = 0;
            foreach (var a in arrays) total += a.Length;
            var result = new byte[total];
            int pos = 0;
            foreach (var a in arrays) { Array.Copy(a, 0, result, pos, a.Length); pos += a.Length; }
            return result;
        }

        // ── Private ───────────────────────────────────────────────────────────

        private static byte[] BuildBattleMovePacket(int moveType, int id)
        {
            // Field 4 = 0 matches real client (inspector: 08 01 10 00 20 00 for attack slot 0).
            byte[] bmmsg = Concat(
                VarintField(1, moveType),
                VarintField(2, id),
                VarintField(4, 0)
            );
            byte[] proto = Concat(
                VarintField(1, TypeBatMov),
                LenDelimField(7, bmmsg)
            );
            return WrapPacket(proto);
        }
    }
}
