using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using NUnit.Framework;
using PBOProtocol;

namespace PBOProtocol.Tests
{
    /// <summary>
    /// Mocks S→C traffic for Buizel 10→11 + Quick Attack on level-up wire, then compact S→C 65 with misleading party index.
    /// Asserts the client sends C→S 65 with move name Quick Attack for the correct party slot.
    /// </summary>
    [TestFixture]
    public sealed class MoveLearnBuizelQuickAttackTests
    {
        private const long BuizelDbId = 13374001;
        private const long GrotleDbId = 13374002;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            if (string.IsNullOrEmpty(baseDir))
                Assert.Fail("BaseDirectory empty — cannot load pbo_pokemondata.json");
            string json = Path.Combine(baseDir, "pbo_pokemondata.json");
            if (!File.Exists(json))
                Assert.Fail("Missing test data: " + json + " (ensure CopyToOutputDirectory in csproj)");
        }

        private sealed class SentItem
        {
            public readonly int Type;
            public readonly byte[] Body;
            public SentItem(int type, byte[] body)
            {
                Type = type;
                Body = body;
            }
        }

        private sealed class SentCapture
        {
            public readonly List<SentItem> Items = new List<SentItem>();
            public void OnSent(int t, byte[] b)
            {
                Items.Add(new SentItem(t, b != null ? (byte[])b.Clone() : null));
            }
        }

        private sealed class MoveStub
        {
            public readonly string Name;
            public readonly int MoveId;
            public readonly int Pp;
            public readonly int MaxPp;
            public readonly int Slot;
            public MoveStub(string name, int moveId, int pp, int maxPp, int slot)
            {
                Name = name;
                MoveId = moveId;
                Pp = pp;
                MaxPp = maxPp;
                Slot = slot;
            }
        }

        [Test]
        public void Buizel_Level11_Compact65_DecodesOutgoingMoveName()
        {
            var conn = new OfflineGameConnection();
            var cap = new SentCapture();
            var client = new GameClient(conn);
            client.AutoAcceptMoveLearnInFreeSlot = true;
            client.MoveLearnGuessFromLearnsetEnabled = true;
            client.LevelUpTraceEnabled = false;
            client.MoveLearnTraceEnabled = false;
            client.RawPacketSent += cap.OnSent;

            client.Connect("u", "p");
            conn.InjectReceived(BuildOurPokeMessage(27, BuizelDbId, 418, 0, 10, 40,
                new[] { Move("Tackle", 1, 35, 35, 1), Move("Growl", 2, 40, 40, 2) }));
            conn.InjectReceived(BuildOurPokeMessage(27, GrotleDbId, 388, 1, 21, 80,
                new[] { Move("Tackle", 1, 35, 35, 1) }));
            conn.InjectReceived(BuildLevelUpMessage(BuizelDbId, 11, "Quick Attack"));
            conn.InjectReceived(BuildCompactMoveLearn65(4, 4, 3, 3));

            byte[] choiceBody = null;
            for (int i = cap.Items.Count - 1; i >= 0; i--)
            {
                if (cap.Items[i].Type == ProtoBuilder.TypeMoveLearnReq)
                {
                    choiceBody = cap.Items[i].Body;
                    break;
                }
            }
            Assert.That(choiceBody, Is.Not.Null, "no C→S 65 captured");
            string name;
            Assert.That(TryGetNestedMoveNameFromClientLearn65(choiceBody, out name), Is.True);
            Assert.That(name, Is.EqualTo("Quick Attack"));
        }

        private static bool TryGetNestedMoveNameFromClientLearn65(byte[] body, out string moveName)
        {
            moveName = null;
            if (body == null || body.Length < 8) return false;
            int id = ProtoReader.ReadTypeId(body, 2, body.Length - 2);
            if (id != ProtoBuilder.TypeMoveLearnReq) return false;
            var r = new ProtoReader(body, 2, body.Length - 2);
            byte[] nest = r.ReadLenDelim(67);
            if (nest == null) return false;
            var ir = new ProtoReader(nest, 0, nest.Length);
            moveName = ir.ReadString(1);
            return !string.IsNullOrEmpty(moveName);
        }

        private static MoveStub Move(string name, int id, int pp, int maxPp, int slot)
        {
            return new MoveStub(name, id, pp, maxPp, slot);
        }

        private static byte[] BuildOurPokeMessage(int typeId, long dbId, int dex, int slot, int level, int hp,
            MoveStub[] moves)
        {
            var parts = new List<byte[]>
            {
                ProtoBuilder.VarintField(1, dbId),
                ProtoBuilder.VarintField(2, dex),
                ProtoBuilder.VarintField(5, slot),
                ProtoBuilder.VarintField(6, 0),
                ProtoBuilder.VarintField(7, 100),
                ProtoBuilder.VarintField(19, level),
                ProtoBuilder.VarintField(20, hp),
            };
            if (moves != null)
            {
                foreach (var m in moves)
                {
                    byte[] mv = ProtoBuilder.Concat(
                        ProtoBuilder.VarintField(1, m.MoveId),
                        ProtoBuilder.VarintField(2, m.Pp),
                        ProtoBuilder.VarintField(3, m.MaxPp),
                        ProtoBuilder.StringField(4, m.Name),
                        ProtoBuilder.VarintField(6, m.Slot));
                    parts.Add(ProtoBuilder.LenDelimField(4, mv));
                }
            }
            byte[] inner = ProtoBuilder.Concat(parts.ToArray());
            byte[] outer = ProtoBuilder.Concat(
                ProtoBuilder.VarintField(1, typeId),
                ProtoBuilder.LenDelimField(28, inner));
            return WireV1(outer);
        }

        private static byte[] BuildLevelUpMessage(long pokemonId, int level, string levelMove)
        {
            byte[] inner = ProtoBuilder.Concat(
                ProtoBuilder.VarintField(1, level),
                ProtoBuilder.VarintField(2, 0),
                ProtoBuilder.VarintField(3, 1000),
                ProtoBuilder.VarintField(4, pokemonId),
                ProtoBuilder.LenDelimField(5, Encoding.UTF8.GetBytes(levelMove ?? "")));
            byte[] outer = ProtoBuilder.Concat(
                ProtoBuilder.VarintField(1, 36),
                ProtoBuilder.LenDelimField(37, inner));
            return WireV1(outer);
        }

        /// <summary>Compact S→C 65: nested field 57; empty move name; wrong party index.</summary>
        private static byte[] BuildCompactMoveLearn65(int partyNumRaw, int moveBankAction, int moveIdField1, int slotHint)
        {
            byte[] inner = ProtoBuilder.Concat(
                ProtoBuilder.VarintField(1, moveIdField1),
                ProtoBuilder.VarintField(2, partyNumRaw),
                ProtoBuilder.VarintField(3, slotHint),
                ProtoBuilder.VarintField(4, moveBankAction));
            byte[] outer = ProtoBuilder.Concat(
                ProtoBuilder.VarintField(1, ProtoBuilder.TypeMoveLearnReq),
                ProtoBuilder.LenDelimField(57, inner));
            return WireV1(outer);
        }

        private static byte[] WireV1(byte[] protoMessage)
        {
            var buf = new byte[2 + protoMessage.Length];
            buf[0] = 0x00;
            buf[1] = 0x01;
            Buffer.BlockCopy(protoMessage, 0, buf, 2, protoMessage.Length);
            return buf;
        }
    }
}
