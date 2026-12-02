"""Package the approved 玉振 bitmaps with Pillow and macOS iconutil."""

from pathlib import Path
from shutil import copyfile
from subprocess import run
from tempfile import TemporaryDirectory

from PIL import Image


ROOT = Path(__file__).resolve().parents[1]
ART = ROOT / "tools/assets/yuzhen"
WINDOWS = ROOT / "desktop/Verbic/Assets"
MAC = ROOT / "desktop/Verbic.Mac/Assets"
SMALL = (16, 20, 24, 32)


def framed(source, size, inset_ratio):
    side = round(size * inset_ratio)
    badge = source.resize((side, side), Image.Resampling.LANCZOS)
    frame = Image.new("RGBA", (size, size))
    offset = (size - side) // 2
    frame.paste(badge, (offset, offset))
    return frame


def main():
    master = Image.open(ART / "verbic-icon-1024.png").convert("RGBA")
    small = {s: Image.open(ART / f"verbic-icon-{s}.png").convert("RGBA") for s in SMALL}
    # Keep the hand-aligned small frames intact. Larger Windows frames retain
    # the existing 960 / 1024 badge footprint.
    frames = [*small.values(), *(framed(master, s, 960 / 1024) for s in (48, 64, 128, 256))]
    frames[-1].save(WINDOWS / "verbic.ico", sizes=[f.size for f in frames], append_images=frames[:-1])
    master.resize((512, 512), Image.Resampling.LANCZOS).save(WINDOWS / "verbic.png")
    copyfile(ART / "verbic-icon-32.png", WINDOWS / "verbic-32.png")
    copyfile(ART / "tray-template.png", MAC / "tray-template.png")

    with TemporaryDirectory() as tmp:
        iconset = Path(tmp) / "verbic.iconset"
        iconset.mkdir()
        for points in (16, 32, 128, 256, 512):
            for scale in (1, 2):
                size = points * scale
                icon = framed(small.get(size, master), size, 824 / 1024)
                suffix = "@2x" if scale == 2 else ""
                icon.save(iconset / f"icon_{points}x{points}{suffix}.png")
        run(["iconutil", "-c", "icns", str(iconset), "-o", str(MAC / "verbic.icns")], check=True)


if __name__ == "__main__":
    main()
