using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace PBOProtocol
{
    /// <summary>How a cell blocks movement / reads in Tiled for minimap display.</summary>
    public enum PboTileCollisionKind
    {
        /// <summary>No collision tile; walkable.</summary>
        Walkable,
        /// <summary>
        /// LedgeDown / LedgeLeft layer has a tile (thin ledge line between walkable areas — jump-down edge in-game).
        /// CollisionMain is empty here unless overlapped by a solid tile.
        /// </summary>
        LedgeEdge,
        /// <summary>CollisionMain layer has a tile (full cell block — walls, trees, red collision rectangles in the editor).</summary>
        SolidBlock
    }

    /// <summary>Tile position of an NPC trigger from the map <c>objectgroup</c> (property <c>npcId</c>).</summary>
    public sealed class PboMapNpcSpot
    {
        public PboMapNpcSpot(int npcId, int tileX, int tileY)
        {
            NpcId = npcId;
            TileX = tileX;
            TileY = tileY;
        }

        public int NpcId { get; }
        public int TileX { get; }
        public int TileY { get; }
    }

    /// <summary>
    /// Loads PBO <c>.blaze</c> map files (base64-wrapped Tiled XML, same as
    /// <c>game_source_win/pbo-windows/assets/maps/{mapId}.blaze</c>).
    ///
    /// Game JAR (<c>pbo.jar</c>) — not encrypted: <c>com.pbo.game.client.util.ak</c> (<c>PBOEncoder.kt</c>)
    /// encodes with UTF-8 bytes → <c>com.badlogic.gdx.utils.Base64Coder.encode</c>; decode is
    /// <c>Base64Coder.decode</c> → UTF-8 string. Build tool <c>MapConvertor</c> writes <c>.blaze</c> via
    /// <c>com.pbo.game.client.util.ah</c> (NPCMapConversionUtils). Shipped assets decode to raw TMX/XML
    /// (no outer gzip in current maps).
    ///
    /// Walkability uses the <c>CollisionMain</c> tile layer: PBO paints collision/obstacle tiles
    /// on cells that are BLOCKED (walls, water, trees, red collision rectangles in Tiled, etc.). An empty cell (<c>gid == 0</c>)
    /// means <em>no collision tile</em> for that layer.
    /// Optional Tiled layer <c>Grass</c> (when present) marks tiles where the map author painted tall grass / encounter
    /// terrain — same convention as the live game assets (e.g. map <c>501.blaze</c> includes <c>Grass</c>). The bot loads
    /// it for <see cref="IsGrassTile"/> / <see cref="IsWalkableGrassEncounterTile"/>; encounter rolls still happen server-side.
    ///
    /// Separate optional layers <c>LedgeDown</c> and <c>LedgeLeft</c> hold <b>thin ledge edge</b> tiles (linear barrier between
    /// rectangles — jump-down lines). They use different tile GIDs than <c>CollisionMain</c> (e.g. map 501: ledges ~15769–15771 vs solid ~16001).
    /// <see cref="GetCollisionKind"/> distinguishes solid vs ledge for UI; <see cref="IsWalkable"/> is still <c>CollisionMain</c>-only
    /// (ledge-only cells count as walkable for simple pathing — directional ledge rules are game-side).
    /// If no <c>.blaze</c> is loaded, the client treats every tile as walkable for pathing.
    /// NPC positions come from object layers with a <c>npcId</c> property, not from <c>.npc</c> dialogue files.
    ///
    /// <b>World Y vs Tiled rows:</b> <c>.blaze</c> / TMX store <see cref="CollisionMain"/> in Tiled order (row 0 = north/top).
    /// The live PBO client (LibGDX) uses <b>world pixel Y = 0 at the bottom</b> of the map, with Y increasing upward.
    /// That matches LibGDX tiled-map rendering (see <c>com.badlogic.gdx.maps.tiled</c> / <c>TiledMapTileLayer</c> —
    /// screen-to-cell and actor placement use the map pixel height and Y-up world space).
    /// When <see cref="WorldPixelYOriginBottom"/> is true, <see cref="PixelToTileY"/> flips so server positions like
    /// <c>(832, 0)</c> resolve to the <em>south</em> tile row, not row 0.
    /// </summary>
    public sealed class PboBlazeMap
    {
        public const uint GidMask = 0x1FFFFFFFu;

        /// <summary>Map width in tiles.</summary>
        public int Width { get; private set; }
        /// <summary>Map height in tiles.</summary>
        public int Height { get; private set; }
        public int MapId { get; private set; }
        /// <summary>Tile width in pixels (from Tiled XML tilewidth attribute, typically 32).</summary>
        public int TileWidth { get; private set; }
        /// <summary>Tile height in pixels (from Tiled XML tileheight attribute, typically 32).</summary>
        public int TileHeight { get; private set; }

        /// <summary>
        /// If true, server/world pixel Y is measured from the <b>bottom</b> of the map (Y up). If false, Y is from the top (like raw Tiled pixel coords).
        /// Default true for PBO.
        /// </summary>
        public bool WorldPixelYOriginBottom { get; set; } = true;

        /// <summary>NPC trigger tiles parsed from map objects with a <c>npcId</c> property (not from <c>.npc</c> dialogue files).</summary>
        public IReadOnlyList<PboMapNpcSpot> NpcSpots { get; private set; }

        private uint[] _tiles;
        /// <summary>Optional Tiled layers; same dimensions as <see cref="_tiles"/>; <c>null</c> if absent from map XML.</summary>
        private uint[] _ledgeDown;
        private uint[] _ledgeLeft;
        /// <summary>Optional <c>Grass</c> Tiled layer — non-zero gid = grass/encounter paint (see class summary).</summary>
        private uint[] _grass;

        /// <summary>Tile cells with an <c>npcId</c> map object (occupied by an NPC — not a valid step destination).</summary>
        private HashSet<long> _npcTileKeys;

        private static long PackTileKey(int tx, int ty) => ((long)tx << 32) | (uint)ty;

        private PboBlazeMap() { }

        /// <summary>True if this map file contained a <c>Grass</c> layer.</summary>
        public bool HasGrassLayer => _grass != null;

        /// <summary>
        /// True if the <c>Grass</c> layer has a tile at (tx, ty). Fails closed if the layer is missing or out of bounds.
        /// </summary>
        public bool IsGrassTile(int tx, int ty)
        {
            if (_grass == null || !InBounds(tx, ty)) return false;
            return (_grass[ty * Width + tx] & GidMask) != 0;
        }

        /// <summary>Grass tile that is also walkable on <c>CollisionMain</c> — typical wild grinding cells.</summary>
        public bool IsWalkableGrassEncounterTile(int tx, int ty)
            => IsGrassTile(tx, ty) && IsWalkable(tx, ty);

        public bool InBounds(int tx, int ty)
            => (uint)tx < (uint)Width && (uint)ty < (uint)Height;

        /// <summary>
        /// True if the tile at tile-index (tx, ty) is walkable. Out of bounds → false.
        /// CollisionMain: painted tile (gid≠0) = blocked; empty (gid=0) = walkable.
        /// </summary>
        public bool IsWalkable(int tx, int ty)
        {
            if (!InBounds(tx, ty)) return false;
            uint g = _tiles[ty * Width + tx] & GidMask;
            return g == 0;
        }

        /// <summary>
        /// Solid <c>CollisionMain</c> vs ledge-line tiles vs open. Out of bounds → <see cref="PboTileCollisionKind.SolidBlock"/>.
        /// </summary>
        public PboTileCollisionKind GetCollisionKind(int tx, int ty)
        {
            if (!InBounds(tx, ty)) return PboTileCollisionKind.SolidBlock;
            int i = ty * Width + tx;
            if ((_tiles[i] & GidMask) != 0) return PboTileCollisionKind.SolidBlock;
            bool ledge = (_ledgeDown != null && (_ledgeDown[i] & GidMask) != 0)
                || (_ledgeLeft != null && (_ledgeLeft[i] & GidMask) != 0);
            return ledge ? PboTileCollisionKind.LedgeEdge : PboTileCollisionKind.Walkable;
        }

        /// <summary>
        /// True if <c>LedgeDown</c> or <c>LedgeLeft</c> has a tile at this cell (Tiled “ledge” / orange in the bot minimap). Independent of <c>CollisionMain</c>.
        /// </summary>
        public bool IsLedgeMarkedTile(int tx, int ty)
        {
            if (!InBounds(tx, ty)) return false;
            int i = ty * Width + tx;
            return (_ledgeDown != null && (_ledgeDown[i] & GidMask) != 0)
                || (_ledgeLeft != null && (_ledgeLeft[i] & GidMask) != 0);
        }

        /// <summary>
        /// True if a one-way <b>ledge</b> blocks entering <paramref name="toTx"/>,<paramref name="toTy"/> from <paramref name="fromTx"/>,<paramref name="fromTy"/>.
        /// Orthogonal one-tile moves only; otherwise false.
        /// <list type="bullet">
        /// <item><description><b>LedgeDown</b> on the destination: blocks walking <b>north</b> onto that tile (from the tile <em>south</em>, i.e. <c>fromTy == toTy + 1</c> in Tiled coords where Y grows downward). You can still step <b>south</b> onto the tile from above, or pass east/west.</description></item>
        /// <item><description><b>LedgeLeft</b> on the destination: blocks walking <b>west</b> onto that tile from <c>fromTx == toTx + 1</c>.</description></item>
        /// </list>
        /// This matches “cannot climb up through the ledge line from below, but can drop down / walk around” (e.g. regions X1↔X3 allowed, X3→past ledge into X2 blocked when X2 is across the north-facing ledge).
        /// </summary>
        public bool IsLedgeBlockingStep(int fromTx, int fromTy, int toTx, int toTy)
        {
            int ddx = Math.Abs(toTx - fromTx);
            int ddy = Math.Abs(toTy - fromTy);
            if (ddx + ddy != 1) return false;
            if (!InBounds(toTx, toTy)) return false;
            int i = toTy * Width + toTx;
            if (_ledgeDown != null && (_ledgeDown[i] & GidMask) != 0)
            {
                if (fromTx == toTx && fromTy == toTy + 1) return true;
            }
            if (_ledgeLeft != null && (_ledgeLeft[i] & GidMask) != 0)
            {
                if (fromTy == toTy && fromTx == toTx + 1) return true;
            }
            return false;
        }

        /// <summary>
        /// Map object tiles with property <c>npcId</c> are treated as interaction markers (purple in UI),
        /// not hard blockers for movement/pathing. Real blocking should come from <c>CollisionMain</c>
        /// and explicit per-route no-step coordinates in <c>GameClient</c>.
        /// </summary>
        public bool IsNpcOccupiedTile(int tx, int ty)
        {
            return false;
        }

        /// <summary>
        /// One orthogonal tile step: open on <c>CollisionMain</c>, destination not an <see cref="IsNpcOccupiedTile"/>, and not blocked by a one-way ledge (see <see cref="IsLedgeBlockingStep"/>).
        /// </summary>
        public bool IsWalkableStep(int fromTx, int fromTy, int toTx, int toTy)
        {
            if (!InBounds(toTx, toTy) || !IsWalkable(toTx, toTy)) return false;
            if (IsNpcOccupiedTile(toTx, toTy)) return false;
            return !IsLedgeBlockingStep(fromTx, fromTy, toTx, toTy);
        }

        /// <summary>
        /// True if the world-pixel position (px, py) is on a walkable tile (uses <see cref="PixelToTileX"/> / <see cref="PixelToTileY"/>).
        /// </summary>
        public bool IsWalkablePixel(int px, int py)
            => IsWalkable(PixelToTileX(px), PixelToTileY(py));

        /// <summary>Converts a world pixel X coordinate to a Tiled column index (west = 0).</summary>
        public int PixelToTileX(int px)
        {
            int tw = TileWidth <= 0 ? 32 : TileWidth;
            return px / tw;
        }

        /// <summary>Converts a world pixel Y to a Tiled row index (north/top = 0), honoring <see cref="WorldPixelYOriginBottom"/>.</summary>
        public int PixelToTileY(int py)
        {
            int th = TileHeight <= 0 ? 32 : TileHeight;
            if (Height <= 0)
                return 0;

            if (!WorldPixelYOriginBottom)
            {
                int ty = py / th;
                if (ty < 0) ty = 0;
                if (ty >= Height) ty = Height - 1;
                return ty;
            }

            int rowFromBottom = py < 0 ? 0 : py / th;
            if (rowFromBottom >= Height)
                rowFromBottom = Height - 1;
            return Height - 1 - rowFromBottom;
        }

        public static bool TryLoadFile(string blazePath, int mapId, out PboBlazeMap map)
        {
            map = null;
            if (string.IsNullOrEmpty(blazePath) || !File.Exists(blazePath)) return false;
            string xml;
            try
            {
                xml = DecodeBlazeToXml(File.ReadAllText(blazePath, Encoding.UTF8));
            }
            catch
            {
                return false;
            }

            return TryParseTiledXml(xml, mapId, out map);
        }

        internal static string DecodeBlazeToXml(string blazeText)
        {
            // Align with LibGDX Base64Coder: standard alphabet (+ /), padding '='. Strip all whitespace
            // so line-wrapped base64 (if ever used) still decodes — same idea as layer <data> handling.
            string raw = StripBase64Whitespace(blazeText);
            if (raw.Length == 0)
                throw new InvalidDataException("empty .blaze payload");

            byte[] b = Convert.FromBase64String(raw);

            int off = 0;
            if (b.Length >= 3 && b[0] == 0xEF && b[1] == 0xBB && b[2] == 0xBF)
                off = 3;

            if (LooksLikeUtf8Xml(b, off))
                return Encoding.UTF8.GetString(b, off, b.Length - off);

            // Hypothetical: whole map gzip-compressed then base64 (not present in current game assets).
            try
            {
                using (var ms = new MemoryStream(b, off, b.Length - off))
                using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                using (var outMs = new MemoryStream())
                {
                    gz.CopyTo(outMs);
                    return Encoding.UTF8.GetString(outMs.ToArray());
                }
            }
            catch
            {
                // zlib-wrapped outer payload (hypothetical)
                if (b.Length - off > 6)
                {
                    try
                    {
                        using (var ms = new MemoryStream(b, off + 2, b.Length - off - 2))
                        using (var def = new DeflateStream(ms, CompressionMode.Decompress))
                        using (var outMs = new MemoryStream())
                        {
                            def.CopyTo(outMs);
                            byte[] dec = outMs.ToArray();
                            if (LooksLikeUtf8Xml(dec, 0))
                                return Encoding.UTF8.GetString(dec);
                        }
                    }
                    catch
                    {
                        /* fall through */
                    }
                }

                return Encoding.UTF8.GetString(b, off, b.Length - off);
            }
        }

        private static string StripBase64Whitespace(string s)
        {
            int n = s.Length;
            var sb = new StringBuilder(n);
            for (int i = 0; i < n; i++)
            {
                char c = s[i];
                if (!char.IsWhiteSpace(c))
                    sb.Append(c);
            }
            return sb.ToString();
        }

        private static bool LooksLikeUtf8Xml(byte[] b, int off)
        {
            if (b.Length - off < 2)
                return false;
            if (b[off] != (byte)'<')
                return false;
            if (b.Length - off >= 5 && b[off + 1] == (byte)'?' && b[off + 2] == (byte)'x')
                return true;
            // <map ...> without declaration
            return b.Length - off >= 4 && b[off + 1] == (byte)'m' && b[off + 2] == (byte)'a' && b[off + 3] == (byte)'p';
        }

        internal static bool TryParseTiledXml(string xml, int mapId, out PboBlazeMap map)
        {
            map = null;
            if (string.IsNullOrEmpty(xml)) return false;

            XDocument doc;
            try
            {
                doc = XDocument.Parse(xml, LoadOptions.PreserveWhitespace);
            }
            catch
            {
                return false;
            }

            XElement root = doc.Root;
            if (root == null || !string.Equals(root.Name.LocalName, "map", StringComparison.OrdinalIgnoreCase))
                return false;

            int w = ReadIntAttr(root, "width");
            int h = ReadIntAttr(root, "height");
            if (w <= 0 || h <= 0 || w > 4096 || h > 4096) return false;

            int tileW = ReadIntAttr(root, "tilewidth");
            int tileH = ReadIntAttr(root, "tileheight");
            if (tileW <= 0) tileW = 32;
            if (tileH <= 0) tileH = 32;

            IReadOnlyList<PboMapNpcSpot> npcSpots = ExtractNpcSpots(root, tileW, tileH);
            var npcTileKeys = new HashSet<long>();
            foreach (var s in npcSpots)
                npcTileKeys.Add(PackTileKey(s.TileX, s.TileY));

            XElement layer = FindCollisionLayer(root);
            if (layer == null) return false;

            XElement data = layer.Element("data") ?? layer.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "data", StringComparison.OrdinalIgnoreCase));
            if (data == null) return false;

            byte[] rawLayer;
            try
            {
                rawLayer = DecodeLayerData(data);
            }
            catch
            {
                return false;
            }

            uint[] tiles = DecodeRawLayerToGids(rawLayer, w, h);
            if (tiles == null) return false;

            TryLoadNamedLayerGids(root, "LedgeDown", w, h, out uint[] ledgeDown);
            TryLoadNamedLayerGids(root, "LedgeLeft", w, h, out uint[] ledgeLeft);
            TryLoadNamedLayerGids(root, "Grass", w, h, out uint[] grass);

            map = new PboBlazeMap
            {
                Width = w,
                Height = h,
                MapId = mapId,
                TileWidth = tileW,
                TileHeight = tileH,
                _tiles = tiles,
                _ledgeDown = ledgeDown,
                _ledgeLeft = ledgeLeft,
                _grass = grass,
                NpcSpots = npcSpots,
                _npcTileKeys = npcTileKeys
            };
            return true;
        }

        private static uint[] DecodeRawLayerToGids(byte[] rawLayer, int w, int h)
        {
            int expected = w * h * 4;
            if (rawLayer == null || rawLayer.Length < expected) return null;
            var tiles = new uint[w * h];
            for (int i = 0; i < w * h; i++)
            {
                tiles[i] = BitConverter.ToUInt32(rawLayer, i * 4);
                if (!BitConverter.IsLittleEndian)
                    tiles[i] = SwapUInt32(tiles[i]);
            }
            return tiles;
        }

        private static bool TryLoadNamedLayerGids(XElement mapRoot, string layerName, int w, int h, out uint[] gids)
        {
            gids = null;
            XElement layer = FindLayerByName(mapRoot, layerName);
            if (layer == null) return false;
            XElement data = layer.Element("data")
                ?? layer.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "data", StringComparison.OrdinalIgnoreCase));
            if (data == null) return false;
            byte[] raw;
            try
            {
                raw = DecodeLayerData(data);
            }
            catch
            {
                return false;
            }

            gids = DecodeRawLayerToGids(raw, w, h);
            return gids != null;
        }

        private static XElement FindLayerByName(XElement mapEl, string name)
        {
            foreach (XElement layer in mapEl.Elements().Where(e => string.Equals(e.Name.LocalName, "layer", StringComparison.OrdinalIgnoreCase)))
            {
                XAttribute na = layer.Attribute("name");
                if (na != null && string.Equals(na.Value, name, StringComparison.OrdinalIgnoreCase))
                    return layer;
            }
            return null;
        }

        private static IReadOnlyList<PboMapNpcSpot> ExtractNpcSpots(XElement mapEl, int tileW, int tileH)
        {
            var list = new List<PboMapNpcSpot>();

            foreach (XElement og in mapEl.Elements().Where(e => string.Equals(e.Name.LocalName, "objectgroup", StringComparison.OrdinalIgnoreCase)))
            {
                foreach (XElement obj in og.Elements().Where(e => string.Equals(e.Name.LocalName, "object", StringComparison.OrdinalIgnoreCase)))
                {
                    int npcId = ReadObjectPropertyInt(obj, "npcId");
                    if (npcId < 0)
                        continue;

                    double ox = ReadDoubleAttr(obj, "x");
                    double oy = ReadDoubleAttr(obj, "y");
                    int tx = (int)Math.Floor(ox / tileW);
                    int ty = (int)Math.Floor(oy / tileH);
                    list.Add(new PboMapNpcSpot(npcId, tx, ty));
                }
            }

            return new ReadOnlyCollection<PboMapNpcSpot>(list);
        }

        private static int ReadObjectPropertyInt(XElement objectEl, string propName)
        {
            XElement props = objectEl.Element("properties")
                ?? objectEl.Elements().FirstOrDefault(e => string.Equals(e.Name.LocalName, "properties", StringComparison.OrdinalIgnoreCase));
            if (props == null)
                return -1;

            foreach (XElement p in props.Elements().Where(e => string.Equals(e.Name.LocalName, "property", StringComparison.OrdinalIgnoreCase)))
            {
                XAttribute n = p.Attribute("name");
                if (n == null || !string.Equals(n.Value, propName, StringComparison.OrdinalIgnoreCase))
                    continue;
                XAttribute v = p.Attribute("value");
                if (v == null)
                    continue;
                if (int.TryParse(v.Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int id))
                    return id;
            }

            return -1;
        }

        private static double ReadDoubleAttr(XElement el, string name)
        {
            XAttribute a = el.Attribute(name);
            if (a == null)
                return 0;
            double.TryParse(a.Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v);
            return v;
        }

        private static uint SwapUInt32(uint v)
        {
            return (v >> 24) | ((v >> 8) & 0xFF00) | ((v << 8) & 0xFF0000) | (v << 24);
        }

        private static XElement FindCollisionLayer(XElement mapEl)
        {
            foreach (XElement layer in mapEl.Elements().Where(e => string.Equals(e.Name.LocalName, "layer", StringComparison.OrdinalIgnoreCase)))
            {
                XAttribute name = layer.Attribute("name");
                if (name == null) continue;
                if (string.Equals(name.Value, "CollisionMain", StringComparison.OrdinalIgnoreCase))
                    return layer;
            }

            foreach (XElement layer in mapEl.Elements().Where(e => string.Equals(e.Name.LocalName, "layer", StringComparison.OrdinalIgnoreCase)))
            {
                XAttribute name = layer.Attribute("name");
                if (name != null && name.Value.IndexOf("collision", StringComparison.OrdinalIgnoreCase) >= 0)
                    return layer;
            }

            return null;
        }

        private static byte[] DecodeLayerData(XElement data)
        {
            XAttribute enc = data.Attribute("encoding");
            XAttribute comp = data.Attribute("compression");
            string text = data.Value.Trim().Replace("\r", "").Replace("\n", "").Replace(" ", "");
            if (enc == null || !string.Equals(enc.Value, "base64", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("layer data must be base64");

            byte[] decoded = Convert.FromBase64String(text);
            if (comp != null && string.Equals(comp.Value, "gzip", StringComparison.OrdinalIgnoreCase))
            {
                using (var ms = new MemoryStream(decoded))
                using (var gz = new GZipStream(ms, CompressionMode.Decompress))
                using (var outMs = new MemoryStream())
                {
                    gz.CopyTo(outMs);
                    return outMs.ToArray();
                }
            }

            if (comp != null && string.Equals(comp.Value, "zlib", StringComparison.OrdinalIgnoreCase))
            {
                if (decoded.Length < 2) throw new InvalidDataException("zlib");
                using (var ms = new MemoryStream(decoded, 2, decoded.Length - 2))
                using (var def = new DeflateStream(ms, CompressionMode.Decompress))
                using (var outMs = new MemoryStream())
                {
                    def.CopyTo(outMs);
                    return outMs.ToArray();
                }
            }

            return decoded;
        }

        private static int ReadIntAttr(XElement el, string name)
        {
            XAttribute a = el.Attribute(name);
            if (a == null) return 0;
            int.TryParse(a.Value, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int v);
            return v;
        }
    }
}
