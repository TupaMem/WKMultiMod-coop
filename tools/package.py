#!/usr/bin/env python3
"""Build release archives from a compiled build.

Usage: python3 tools/package.py [BUILD_DIR] [OUT_DIR] [--formats r2modman,full]
  BUILD_DIR: folder with WKMultiPlayerMod.dll, WKMultiPlayerMod.Shared.dll, texts_*.json (default bin/Release)
  OUT_DIR:   where the zips go (default dist)
Produces (default, release format):
  WKMultiMod-coop-<ver>.zip           r2modman / Thunderstore package, the only release asset
Optional with --formats full:
  WKMultiMod-coop-<ver>-full.zip      game folder package (BepInEx + plugin)
"""
import json, os, re, sys, zipfile

FORMATS = {"r2modman"}
if "--formats" in sys.argv:
    i = sys.argv.index("--formats")
    FORMATS = set(sys.argv[i + 1].split(","))
    del sys.argv[i:i + 2]

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
BUILD = os.path.abspath(sys.argv[1]) if len(sys.argv) > 1 else os.path.join(ROOT, "bin", "Release")
OUT = os.path.abspath(sys.argv[2]) if len(sys.argv) > 2 else os.path.join(ROOT, "dist")
PKG = os.path.join(ROOT, "package")
PLUGIN_DIR = "BepInEx/plugins/WKMultiMod-coop"

csproj = open(os.path.join(ROOT, "src", "Core", "WKMultiPlayerMod.csproj"), encoding="utf-8-sig").read()
version = ".".join(re.search(r"<Version>([\d.]+)</Version>", csproj).group(1).split(".")[:3])
manifest = json.load(open(os.path.join(PKG, "manifest.json"), encoding="utf-8"))
assert manifest["version_number"] == version, f"package/manifest.json {manifest[version_number]} != csproj {version}"

build_files = ["WKMultiPlayerMod.dll", "WKMultiPlayerMod.Shared.dll", "texts_en.json", "texts_zh.json"]
for f in build_files:
    assert os.path.isfile(os.path.join(BUILD, f)), f"missing build output {f} in {BUILD}"
plugin = [(os.path.join(BUILD, f), f) for f in build_files]
plugin += [(os.path.join(PKG, "assets", f), f) for f in sorted(os.listdir(os.path.join(PKG, "assets")))]
plugin += [(os.path.join(ROOT, "README.md"), "README.md"), (os.path.join(ROOT, "LICENSE"), "LICENSE")]

os.makedirs(OUT, exist_ok=True)
outputs = []
full = os.path.join(OUT, f"WKMultiMod-coop-{version}-full.zip")
if "full" in FORMATS:
  with zipfile.ZipFile(full, "w", zipfile.ZIP_DEFLATED) as z:
      bep = os.path.join(PKG, "bepinex")
      for dirpath, _, files in os.walk(bep):
          for f in files:
              src = os.path.join(dirpath, f)
              rel = os.path.relpath(src, bep).replace(os.sep, "/")
              z.write(src, "BepInEx/NOTICE-BepInEx.txt" if rel == "NOTICE.txt" else rel)
      for src, name in plugin:
          z.write(src, f"{PLUGIN_DIR}/{name}")
      z.write(os.path.join(PKG, "INSTALL.txt"), "INSTALL-WKMultiMod-coop.txt")

# r2modman / Thunderstore layout: manifest.json and the plugin files at the archive root
r2 = os.path.join(OUT, f"WKMultiMod-coop-{version}.zip")
if "r2modman" in FORMATS:
    with zipfile.ZipFile(r2, "w", zipfile.ZIP_DEFLATED) as z:
        z.write(os.path.join(PKG, "manifest.json"), "manifest.json")
        for src, name in plugin:
            z.write(src, name)
        z.write(os.path.join(PKG, "INSTALL.txt"), "INSTALL.txt")

for p in [x for x, f in ((full, "full"), (r2, "r2modman")) if f in FORMATS]:
    with zipfile.ZipFile(p) as z:
        assert z.testzip() is None
        print(p, os.path.getsize(p), "bytes,", len(z.namelist()), "files")
