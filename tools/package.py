#!/usr/bin/env python3
"""Build release archives from a compiled build.

Usage: python3 tools/package.py [BUILD_DIR] [OUT_DIR]
  BUILD_DIR: folder with WKMultiPlayerMod.dll, WKMultiPlayerMod.Shared.dll, texts_*.json (default bin/Release)
  OUT_DIR:   where the zips go (default dist)
Produces:
  WKMultiMod-coop-<ver>-full.zip      game folder package (BepInEx + plugin), nothing else to download
  WKMultiMod-coop-<ver>-r2modman.zip  Thunderstore-format package for r2modman "Import local mod"
"""
import json, os, re, sys, zipfile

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
full = os.path.join(OUT, f"WKMultiMod-coop-{version}-full.zip")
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

r2 = os.path.join(OUT, f"WKMultiMod-coop-{version}-r2modman.zip")
with zipfile.ZipFile(r2, "w", zipfile.ZIP_DEFLATED) as z:
    z.write(os.path.join(PKG, "manifest.json"), "manifest.json")
    for src, name in plugin:
        z.write(src, name)
    z.write(os.path.join(PKG, "INSTALL.txt"), "INSTALL.txt")

for p in (full, r2):
    with zipfile.ZipFile(p) as z:
        assert z.testzip() is None
        print(p, os.path.getsize(p), "bytes,", len(z.namelist()), "files")
