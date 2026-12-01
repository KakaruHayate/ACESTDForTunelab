#!/usr/bin/env python3
"""Convert TuneLab voicebank resource packs (*.tlx) into plain voicebank zips.

Layout produced (one per ZIP):
  acestd-voicebank-<id>/
    voicebank.json      # identification config, bank=".", index="index.json"
    index.json
    *.m4a
    README.txt

The user extracts all zips into one ordinary folder, then picks that folder in
TuneLab: Settings -> Extensions -> ACE_std -> Voicebank folder. The engine scans
the folder recursively for voicebank.json; no TuneLab extension is involved.
"""
import argparse, json, os, zipfile, shutil

def convert(src_tlx, out_dir):
    with zipfile.ZipFile(src_tlx) as z:
        cfg = json.loads(z.read("voicebank.json").decode("utf-8"))
        bank = cfg["id"]
        bank_prefix = f"banks/{bank}/"
        names = [n for n in z.namelist() if n.startswith(bank_prefix) and n.endswith((".m4a", "index.json"))]
        root = f"acestd-voicebank-{bank}"
        out_zip = os.path.join(out_dir, root + ".zip")
        cfg2 = dict(cfg)
        cfg2["bank"] = "."
        cfg2["index"] = "index.json"
        readme = (
            f"{cfg.get('name', bank)}\n"
            "ACE_std voicebank\n\n"
            "Extract this folder anywhere, then in TuneLab:\n"
            "  Settings -> Extensions -> ACE_std -> Voicebank folder\n"
            "choose the folder that contains this voicebank (or a parent folder).\n"
            "Restart TuneLab after adding/removing voicebanks so the source list refreshes.\n"
        )
        with zipfile.ZipFile(out_zip, "w", zipfile.ZIP_DEFLATED, compresslevel=6, allowZip64=True) as w:
            def put(name, data):
                zi = zipfile.ZipInfo(root + "/" + name, date_time=(2026, 12, 1, 0, 0, 0))
                zi.compress_type = zipfile.ZIP_DEFLATED
                zi.external_attr = 0o644 << 16
                w.writestr(zi, data)
            put("voicebank.json", json.dumps(cfg2, ensure_ascii=False, indent=2).encode("utf-8"))
            put("README.txt", readme.encode("utf-8"))
            for name in names:
                rel = name[len(bank_prefix):]
                put(rel, z.read(name))
        return out_zip, len(names), os.path.getsize(out_zip)

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--packs", required=True, help="directory containing acestd-voicebank-*.tlx")
    ap.add_argument("--out", required=True)
    args = ap.parse_args()
    os.makedirs(args.out, exist_ok=True)
    for f in sorted(os.listdir(args.packs)):
        if not (f.startswith("acestd-voicebank-") and f.endswith(".tlx")):
            continue
        p = os.path.join(args.packs, f)
        out, count, size = convert(p, args.out)
        print(f, "->", os.path.basename(out), count, "files", round(size / 1e6, 1), "MB", flush=True)

if __name__ == "__main__":
    main()
