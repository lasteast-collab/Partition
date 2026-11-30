"""Builds tests/fixtures/carvefrag1.img.gz: fragmented JPEGs between random junk (4 KiB clusters), plus
carvefrag-checksums.txt (offset kind sha256). Requires Pillow (restart_marker_rows needs Pillow >= 10.2).
  - a JPEG with restart markers split in two pieces with 7 junk clusters between them (expected: reassembled whole)
  - a JPEG without restart markers split the same way (expected: only its first piece, closed with an EOI marker)
"""
import io, gzip, hashlib, random, pathlib
from PIL import Image
random.seed(29)
out = pathlib.Path(__file__).resolve().parent.parent / "tests" / "fixtures"
C = 4096

def picture(restart):
    im = Image.effect_mandelbrot((800, 600), (-2.2, -1.4, 0.9, 1.4), 120).convert("RGB")
    noise = Image.effect_noise((800, 600), 40).convert("RGB")
    im = Image.blend(im, noise, 0.25)
    b = io.BytesIO()
    if restart: im.save(b, "JPEG", quality=92, restart_marker_rows=1)
    else: im.save(b, "JPEG", quality=92)
    return b.getvalue()

def junk(n):
    while True:
        j = bytearray(random.getrandbits(8) for _ in range(n))
        if j[:3] != b"\xff\xd8\xff": return bytes(j)

img = bytearray(junk(1024 * 1024))
lines = []
a = picture(True); b = picture(False)
assert a.count(b"\xff\xdd") == 1 and b.count(b"\xff\xdd") == 0
for off, data, first_clusters, gap_clusters, kind in ((64 * 1024, a, 12, 7, "whole"), (512 * 1024, b, 10, 20, "partial")):
    first = data[:first_clusters * C]
    rest = data[first_clusters * C:]
    img[off:off + len(first)] = first
    cont = off + len(first) + gap_clusters * C
    img[cont:cont + len(rest)] = rest
    expect = data if kind == "whole" else first + b"\xff\xd9"
    lines.append(f"{off} {kind} {hashlib.sha256(expect).hexdigest()}")
with gzip.open(out / "carvefrag1.img.gz", "wb") as f: f.write(img)
(out / "carvefrag-checksums.txt").write_text("\n".join(lines) + "\n")
print("\n".join(lines), len(a), len(b))
