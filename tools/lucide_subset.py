"""Makes extractor/.../fonts/Lucide-Subset.ttf: the icons the job post image can draw (ADR 0025).

Dev-time only. Needs the lucide-static npm package (ISC) unpacked, and fontTools:

    npm pack lucide-static@1.88.0 && tar xzf lucide-static-1.88.0.tgz
    uvx --from fonttools python tools/lucide_subset.py package/font/lucide.ttf tools/lucide_icons.json \
        extractor/src/talent_reservoir_extractor/fonts/Lucide-Subset.ttf

tools/lucide_icons.json maps icon names to their code points in that release (package/font/info.json). Keep it, the
extractor's ICONS map and CardDesign.Icons in step when adding an icon.
"""

import json
import sys

from fontTools import subset
from fontTools.ttLib import TTFont


def main(source: str, icons_json: str, target: str) -> None:
    font = TTFont(source, lazy=True)
    # The icon font's ligature tables are not needed (icons are drawn by code point) and break subsetting.
    for table in ("GSUB", "GPOS", "GDEF"):
        if table in font:
            del font[table]
    with open(icons_json, encoding="utf-8") as f:
        icons = json.load(f)
    options = subset.Options()
    options.layout_features = []
    options.hinting = False
    options.name_IDs = ["*"]
    options.notdef_outline = True
    subsetter = subset.Subsetter(options)
    subsetter.populate(unicodes=list(icons.values()))
    subsetter.subset(font)
    font.save(target)


if __name__ == "__main__":
    main(*sys.argv[1:4])
