#!/usr/bin/env python3
"""Build the app and tray ICOs with Python 3 and librsvg (rsvg-convert)."""
import argparse
import pathlib
import struct
import subprocess


def render(svg, size):
    return subprocess.run(
        ["rsvg-convert", "-w", str(size), "-h", str(size)],
        input=svg, stdout=subprocess.PIPE, check=True,
    ).stdout


def write_icon(target, svg, sizes):
    pictures = [(size, render(svg, size)) for size in sizes]
    header = struct.pack("<HHH", 0, 1, len(pictures))
    offset = 6 + 16 * len(pictures)
    for size, png in pictures:
        header += struct.pack("<BBBBHHII", size % 256, size % 256, 0, 0, 1, 32, len(png), offset)
        offset += len(png)
    target.write_bytes(header + b"".join(png for _, png in pictures))


def main():
    resources = pathlib.Path(__file__).resolve().parent
    mac_icons = resources.parents[2] / "external/AgentReminders/Assets/icons"
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--mac-icons", type=pathlib.Path, default=mac_icons)
    args = parser.parse_args()

    write_icon(resources / "AgentReminders.ico", (args.mac_icons / "AppIcon.svg").read_bytes(),
               (16, 20, 24, 32, 40, 48, 64, 128, 256))
    tray = (args.mac_icons / "menubar.svg").read_text(encoding="utf-8").strip()
    for theme, ink, dot in (("Light", "#202020", "#B32926"), ("Dark", "#FFFFFF", "#FF766D")):
        normal = tray.replace('stroke="#000"', f'stroke="{ink}"')
        # The dial ends at x=14.4. The dot sits off its top right edge.
        due = normal.removesuffix("</svg>") + f'<circle cx="15" cy="3" r="2.25" fill="{dot}"/></svg>'
        for name, icon in ((f"Tray{theme}", normal), (f"Tray{theme}Due", due)):
            write_icon(resources / f"{name}.ico", icon.encode("utf-8"), (16, 20, 24, 32, 40))


if __name__ == "__main__":
    main()
