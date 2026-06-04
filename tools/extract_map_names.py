# Extract map id -> Tiled map name from game .blaze files (base64 XML).
# Game uses com.pbo.game.client.util.ak (PBOEncoder.kt) + libGDX Base64Coder — no extra cipher.
import base64
import gzip
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2] / "game_source_win" / "pbo-windows" / "assets" / "maps"


def decode_blaze(p: Path) -> str:
    raw = "".join(p.read_text(encoding="utf-8", errors="ignore").split())
    b = base64.b64decode(raw)
    if b.startswith(b"<?xml") or b.startswith(b"<?"):
        return b.decode("utf-8", errors="replace")
    try:
        return gzip.decompress(b).decode("utf-8", errors="replace")
    except OSError:
        return b.decode("utf-8", errors="replace")


def main():
    rows = []
    for p in sorted(ROOT.glob("*.blaze")):
        stem = p.stem
        if not stem.isdigit():
            continue
        mid = int(stem)
        try:
            xml = decode_blaze(p)
        except Exception:
            continue
        m = re.search(r"<map\b[^>]*\bname=\"([^\"]*)\"", xml)
        name = m.group(1) if m else ""
        if not name:
            for prop_name in ("displayName", "mapName", "title", "name"):
                m2 = re.search(
                    r'<property name="' + re.escape(prop_name) + r'" value="([^"]*)"',
                    xml,
                )
                if m2:
                    name = m2.group(1)
                    break
        rows.append((mid, name))

    rows.sort(key=lambda x: x[0])
    out = Path(__file__).resolve().parents[1] / "PPORise" / "Resources" / "map_id_to_name.tsv"
    out.parent.mkdir(parents=True, exist_ok=True)
    with out.open("w", encoding="utf-8") as f:
        f.write("mapId\tname\n")
        for mid, name in rows:
            f.write(f"{mid}\t{name}\n")
    print("Wrote", out, "count", len(rows))


if __name__ == "__main__":
    main()
