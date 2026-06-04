import base64
import gzip
import re
import struct
from pathlib import Path

p = Path(__file__).resolve().parents[2] / "game_source_win" / "pbo-windows" / "assets" / "maps" / "51.blaze"
raw = p.read_text(encoding="utf-8", errors="ignore").strip()
b = base64.b64decode(raw)
xml = b.decode("utf-8") if b.startswith(b"<?xml") else gzip.decompress(b).decode("utf-8")
m = re.search(
    r'<layer[^>]*name="CollisionMain"[^>]*>.*?<data[^>]*>([^<]+)</data>',
    xml,
    re.DOTALL,
)
inner = m.group(1).strip()
d = base64.b64decode(inner)
u = gzip.decompress(d)
w, h = 60, 65
exp = w * h * 4
print("decompressed len", len(u), "expected", exp)
gids = struct.unpack("<{}I".format(len(u) // 4), u[: len(u) // 4 * 4])
masked = [x & 0x1FFFFFFF for x in gids]
nz = sum(1 for x in masked if x != 0)
print("tiles", len(masked), "nonzero", nz)
