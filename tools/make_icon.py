"""Builds app.ico from the user's SVG design.

The icon is redrawn with Pillow rather than converted, so every size gets its own
4x supersampled render instead of being downscaled from one master: a 14/256 stroke
becomes sub-pixel at 16 px and needs its own antialiasing to stay legible.
"""

import io
import math
import os
import struct

from PIL import Image, ImageDraw

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
OUT_DIR = os.path.join(ROOT, "src", "LoudnessMeter.App", "Assets")
ICO_PATH = os.path.join(OUT_DIR, "app.ico")
PREVIEW_PATH = os.path.join(ROOT, "icon-preview.png")

SIZES = [16, 20, 24, 32, 40, 48, 64, 128, 256]
SUPERSAMPLE = 4

# Design tokens, in the 256 x 256 viewBox.
BACKDROP = (0x11, 0x18, 0x27, 255)
TRACK = (255, 255, 255, 56)      # #FFFFFF at 22%
ACCENT = (0x4A, 0xDE, 0x80, 255)
POINTER = (255, 255, 255, 255)

CENTER = 128.0

# The dial pivots at (128, 148), not at the canvas centre: every control point in the
# design (both arc ends and the live-level end) sits exactly 72 units from this point,
# and the needle shares its angle with the green arc's end. Using (128, 128) lifts the
# whole gauge 20 units and detaches the hub from the needle.
PIVOT_X = 128.0
PIVOT_Y = 148.0
ARC_RADIUS = 72.0
STROKE = 14.0

# Degrees measured from 3 o'clock, clockwise (screen coordinates).
ARC_START = 160.0
ARC_TRACK_END = 380.0        # 220 deg sweep through the top
ARC_LEVEL_END = 292.0        # 132 deg = 60% of the sweep, aligned with the needle
NEEDLE_TIP = (146.0, 103.5)
HUB_RADIUS = 13.0


def point(angle_deg, radius=ARC_RADIUS):
    """Pillow/screen angles: 0 deg is 3 o'clock, y grows downwards."""
    rad = math.radians(angle_deg)
    return PIVOT_X + radius * math.cos(rad), PIVOT_Y + radius * math.sin(rad)


def round_capped_arc(draw, start_deg, end_deg, color, scale, radius=ARC_RADIUS, stroke=STROKE):
    """Stroke centred on <radius>, with SVG-style round caps.

    Pillow grows an arc's stroke *inward* from the bounding ellipse, so the box is
    inflated by half the width; otherwise the drawn centreline sits half a stroke
    inside the path and the end caps end up as detached blobs.
    """
    width = stroke * scale
    outer = (radius + stroke / 2.0) * scale
    box = [PIVOT_X * scale - outer, PIVOT_Y * scale - outer,
           PIVOT_X * scale + outer, PIVOT_Y * scale + outer]

    draw.arc(box, start_deg, end_deg, fill=color, width=round(width))

    cap = width / 2.0
    for angle in (start_deg, end_deg):
        x, y = point(angle, radius)
        draw.ellipse([x * scale - cap, y * scale - cap, x * scale + cap, y * scale + cap], fill=color)


def render(size):
    canvas = size * SUPERSAMPLE
    scale = canvas / 256.0

    # At 16-20 px a 14/256 stroke is under one pixel and smears into the background,
    # so small sizes get a bolder cut of the same design rather than a shrunk one.
    bold = 1.85 if size <= 20 else 1.0
    stroke = STROKE * bold

    image = Image.new("RGBA", (canvas, canvas), (0, 0, 0, 0))
    draw = ImageDraw.Draw(image)

    draw.rounded_rectangle(
        [8 * scale, 8 * scale, 248 * scale, 248 * scale],
        radius=52 * scale,
        fill=BACKDROP,
    )

    # The background sweep is translucent, so it has to be composited rather than
    # painted straight onto the canvas (Pillow's draw replaces alpha, it does not blend).
    overlay = Image.new("RGBA", (canvas, canvas), (0, 0, 0, 0))
    round_capped_arc(ImageDraw.Draw(overlay), ARC_START, ARC_TRACK_END, TRACK, scale, stroke=stroke)
    image = Image.alpha_composite(image, overlay)

    draw = ImageDraw.Draw(image)

    # Live level sweep: same origin, clockwise to the pointer angle.
    round_capped_arc(draw, ARC_START, ARC_LEVEL_END, ACCENT, scale, stroke=stroke)

    # Pointer and hub. Both are anchored on the pivot, so the hub covers the needle root.
    needle = (STROKE - 2.0) * bold
    draw.line([PIVOT_X * scale, PIVOT_Y * scale, NEEDLE_TIP[0] * scale, NEEDLE_TIP[1] * scale],
              fill=POINTER, width=round(needle * scale))
    for (x, y) in ((PIVOT_X, PIVOT_Y), NEEDLE_TIP):
        r = needle / 2.0
        draw.ellipse([x * scale - r * scale, y * scale - r * scale,
                      x * scale + r * scale, y * scale + r * scale], fill=POINTER)

    r = HUB_RADIUS * (1.15 if bold > 1 else 1.0)
    draw.ellipse([(PIVOT_X - r) * scale, (PIVOT_Y - r) * scale,
                  (PIVOT_X + r) * scale, (PIVOT_Y + r) * scale], fill=POINTER)

    return image.resize((size, size), Image.LANCZOS)


def write_ico(frames, path):
    """Vista+ icon file with PNG-compressed entries, one per size."""
    payloads = []
    for frame in frames:
        buffer = io.BytesIO()
        frame.save(buffer, format="PNG", optimize=True)
        payloads.append(buffer.getvalue())

    header = struct.pack("<HHH", 0, 1, len(frames))
    offset = len(header) + 16 * len(frames)

    entries = b""
    for frame, data in zip(frames, payloads):
        side = 0 if frame.width >= 256 else frame.width
        entries += struct.pack("<BBBBHHII", side, side, 0, 0, 1, 32, len(data), offset)
        offset += len(data)

    with open(path, "wb") as handle:
        handle.write(header + entries + b"".join(payloads))


def main():
    os.makedirs(OUT_DIR, exist_ok=True)
    frames = [render(size) for size in SIZES]
    write_ico(frames, ICO_PATH)
    frames[-1].save(PREVIEW_PATH)

    print(f"wrote {ICO_PATH} ({os.path.getsize(ICO_PATH)} bytes, sizes {SIZES})")
    print(f"wrote {PREVIEW_PATH}")


if __name__ == "__main__":
    main()
