#!/usr/bin/env python3
"""Build ACE_std plain voicebank zips from ACESamplers + TIFA c maps.

Layout of each ZIP:
  acestd-voicebank-<bank>/
    voicebank.json       # identification config (bank=".", index="index.json")
    index.json
    *.m4a

The user extracts the ZIPs into an ordinary folder, then picks that folder in
TuneLab: Settings -> Extensions -> ACE_std -> Voicebank folder. The engine scans
the folder recursively for voicebank.json; voicebanks are NOT TuneLab extensions.
"""
import argparse, json, os, re, statistics, wave, zipfile, shutil

NOTE_MIDI = {'C':0,'C#':1,'D':2,'D#':3,'E':4,'F':5,'F#':6,'G':7,'G#':8,'A':9,'A#':10,'B':11}
VALID_NOTES = ["G#3","B3","D4","F4","G#4","B4","D5","F5","G#5"]
NOTE_RANGE = [56, 80]

BANKS = [
    # id, Chinese display, pack description
    ("utai", "小夜", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("kula", "小艾", "ACE 虚拟歌姬 std 声源：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("acfun", "AC娘", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("chuci", "楚瓷", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("huolian", "火涟", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("lioy", "鲤沅", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("miao", "小莫", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("qixuan", "绮萱", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("tarara", "嗒啦啦", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("xiaojiuxian", "小酒仙", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("yishiqi", "伊拾七", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
    ("yunhao", "云灏", "ACE std 声库：410 音节 × 9 录制音高（G#3–G#5）。"),
]
BANK_IDS = [b[0] for b in BANKS]

def note_to_midi(n):
    return 12 * (int(n[-1]) + 1) + NOTE_MIDI[n[:-1]]

def read_loop_table(path):
    loops = {}
    if not os.path.exists(path):
        return loops
    for line in open(path, encoding="utf-8"):
        parts = line.strip().split(",")
        if len(parts) == 3:
            try:
                loops[parts[0]] = (int(parts[1]), int(parts[2]))
            except ValueError:
                pass
    return loops

def parse_tifa(outdir, pad=0.3):
    """Return {(bank,syl,note): pre_ms} from TIFA TextGrids named bank__syl__note."""
    import re as _re
    rows = {}
    if not os.path.isdir(outdir):
        return rows
    for fn in os.listdir(outdir):
        if not fn.endswith(".TextGrid"):
            continue
        base = fn[:-len(".TextGrid")]
        parts = base.split("__")
        if len(parts) != 3:
            continue
        bank, syl, note = parts
        try:
            txt = open(os.path.join(outdir, fn), encoding="utf-8").read()
            m = _re.search(r'name = "phones"(.*?)(?=name = "|$)', txt, _re.S)
            if not m:
                continue
            phones = [(float(a), float(b), c) for a, b, c in
                      _re.findall(r'xmin = ([0-9.]+)\s+xmax = ([0-9.]+)\s+text = "([^"]*)"', m.group(1))]
            phones = [x for x in phones if x[2] not in ("SP", "AP", "EP", "GS", "")]
            if not phones:
                continue
            t0 = phones[0][0] - pad
            t1 = phones[1][0] - pad if len(phones) >= 2 else None
            if t1 is None or t0 > 0.08 or not (0.0 <= t1 <= 0.30):
                continue
            rows[(bank, syl, note)] = round(t1 * 1000.0, 1)
        except Exception:
            continue
    return rows

def load_existing_c(path):
    """boundaries_persample.json: {bank:{syl:{note:{pre_ms,...}}}} -> (bank,syl,note)."""
    out = {}
    if not os.path.exists(path):
        return out
    data = json.load(open(path, encoding="utf-8"))
    for bank, syls in data.items():
        for syl, notes in syls.items():
            for note, d in notes.items():
                v = d.get("pre_ms")
                if v is not None:
                    out[(bank, syl, note)] = float(v)
    return out

def class_default(syl, phones):
    init = phones[0] if len(phones) >= 2 else ""
    table = {"y":45,"w":45,"b":45,"p":45,"d":45,"t":45,"g":45,"k":45,"m":35,"n":35,
             "l":35,"r":35,"f":75,"h":75,"j":55,"q":55,"x":55,"zh":90,"ch":90,"sh":90,
             "z":85,"c":85,"s":85}
    return table.get(init, 50.0)

def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--samplers", required=True, help="extracted ACESamplers/ACESamplers")
    ap.add_argument("--wav-root-new", required=True, help="decoded new banks root (bank/*.wav)")
    ap.add_argument("--wav-root-utai", required=True)
    ap.add_argument("--wav-root-kula", required=True)
    ap.add_argument("--existing-c", required=True, help="boundaries_persample.json from v0.4")
    ap.add_argument("--tifa-new", required=True, help="new TIFA TextGrid directory")
    ap.add_argument("--phones-dict", required=True, help="ds-zh-pinyin-lite.txt")
    ap.add_argument("--out", required=True, help="output directory for *.tlx")
    args = ap.parse_args()

    phones = {}
    for line in open(args.phones_dict, encoding="utf-8"):
        line = line.rstrip("\n")
        if "\t" in line:
            k, v = line.split("\t", 1)
            phones[k] = v.split()
    # rare syllable aliases used by the banks but absent/variant in the dictionary
    phones["lue"] = ["l", "ve"]
    phones["nue"] = ["n", "ve"]
    phones["n"] = ["n"]

    c_map = load_existing_c(args.existing_c)
    c_map.update(parse_tifa(args.tifa_new))

    os.makedirs(args.out, exist_ok=True)
    wav_roots = {b: os.path.join(args.wav_root_new, b) for b in BANK_IDS if b not in ("utai", "kula")}
    wav_roots["utai"] = args.wav_root_utai
    wav_roots["kula"] = args.wav_root_kula

    summary = {}
    for bank, cn, desc in BANKS:
        src_dir = os.path.join(args.samplers, bank)
        wav_dir = wav_roots[bank]
        if not os.path.isdir(src_dir) or not os.path.isdir(wav_dir):
            print("SKIP", bank, "missing dir")
            continue
        loops = read_loop_table(os.path.join(src_dir, f"{bank}.txt"))
        entries = []
        missing_loop = 0
        missing_c = 0
        # per syllable median fallback for invalid TIFA samples
        by_syl_c = {}
        for (b, syl, note), v in c_map.items():
            if b == bank:
                by_syl_c.setdefault(syl, []).append(v)
        syl_median = {s: statistics.median(vs) for s, vs in by_syl_c.items() if vs}
        for f in sorted(os.listdir(src_dir)):
            if not f.endswith(".m4a"):
                continue
            base = f[:-4]
            m = re.match(r"^(.+)_cut_([A-G]#?\d)(wav)?$", base)
            if not m or m.group(3):
                continue
            syl, note = m.group(1), m.group(2)
            if note not in VALID_NOTES:
                continue
            wav = os.path.join(wav_dir, base + ".wav")
            if not os.path.exists(wav):
                continue
            with wave.open(wav, "rb") as w:
                frames = w.getnframes()
            lp = loops.get(base)
            if lp is None:
                missing_loop += 1
                lp = (0, max(1, min(frames - 1, frames // 2)))
            c = c_map.get((bank, syl, note))
            if len(phones.get(syl, [syl])) <= 1:
                c = 0.0          # zero-initial / single-phone syllable: no consonant boundary
            elif c is None:
                c = syl_median.get(syl)
                if c is None:
                    c = class_default(syl, phones.get(syl, [syl]))
                    missing_c += 1
            entries.append({
                "s": syl, "m": note_to_midi(note),
                "a": max(0, min(lp[0], frames - 1)),
                "b": max(1, min(lp[1], frames)),
                "n": frames, "c": int(round(c * 44.1)), "f": f,
            })
        entries.sort(key=lambda e: (e["s"], e["m"]))
        syls = sorted({e["s"] for e in entries})
        index = {
            "format": "ace-std-banks-1",
            "sourceSampleRate": 44100,
            "voiceId": bank,
            "name": cn,
            "noteRange": NOTE_RANGE,
            "syllables": syls,
            "entries": entries,
        }
        pack_dir = os.path.join(args.out, "_build", f"acestd-voicebank-{bank}")
        if os.path.exists(pack_dir):
            shutil.rmtree(pack_dir)
        os.makedirs(pack_dir)
        json.dump(index, open(os.path.join(pack_dir, "index.json"), "w", encoding="utf-8"),
                  ensure_ascii=False, separators=(",", ":"))
        for e in entries:
            shutil.copyfile(os.path.join(src_dir, e["f"]), os.path.join(pack_dir, e["f"]))
        # 声库自身的识别配置：普通解压文件夹；引擎递归扫描 voicebank.json。
        voicebank_cfg = {
            "format": "acestd-voicebank-1",
            "engine": "ACEStd",
            "id": bank,
            "name": f"{cn} ({bank})",
            "version": "1.0.0",
            "description": desc,
            "bank": ".",
            "index": "index.json",
        }
        json.dump(voicebank_cfg, open(os.path.join(pack_dir, "voicebank.json"), "w", encoding="utf-8"),
                  ensure_ascii=False, indent=2)
        open(os.path.join(pack_dir, "README.txt"), "w", encoding="utf-8", newline="\n").write(
            f"{cn} ({bank})\nACE_std voicebank\n\n"
            "Extract this folder anywhere, then in TuneLab:\n"
            "  Settings -> Extensions -> ACE_std -> Voicebank folder\n"
            "choose the parent folder that contains it. Restart TuneLab after adding/removing banks.\n")
        # 普通 zip：根目录 acestd-voicebank-<id>/，用户解压后由插件扫描
        out_zip = os.path.join(args.out, f"acestd-voicebank-{bank}.zip")
        if os.path.exists(out_zip):
            os.remove(out_zip)
        with zipfile.ZipFile(out_zip, "w", zipfile.ZIP_DEFLATED, compresslevel=6, allowZip64=True) as z:
            for root, _, names in os.walk(pack_dir):
                for n in sorted(names):
                    p = os.path.join(root, n)
                    rel = os.path.relpath(p, pack_dir).replace("\\", "/")
                    zi = zipfile.ZipInfo(f"acestd-voicebank-{bank}/{rel}", date_time=(2026, 12, 1, 0, 0, 0))
                    zi.compress_type = zipfile.ZIP_DEFLATED
                    zi.external_attr = 0o644 << 16
                    with open(p, "rb") as f, z.open(zi, "w") as w:
                        while True:
                            chunk = f.read(1 << 20)
                            if not chunk:
                                break
                            w.write(chunk)
        shutil.rmtree(pack_dir)
        summary[bank] = {"entries": len(entries), "syllables": len(syls),
                         "missing_loop": missing_loop, "default_c": missing_c,
                         "zip_bytes": os.path.getsize(out_zip)}
        print(bank, summary[bank], flush=True)
        shutil.rmtree(pack_dir)
        summary[bank] = {"entries": len(entries), "syllables": len(syls),
                         "missing_loop": missing_loop, "default_c": missing_c,
                         "tlx_bytes": os.path.getsize(tlx)}
        print(bank, summary[bank], flush=True)
    json.dump(summary, open(os.path.join(args.out, "summary.json"), "w", encoding="utf-8"),
              ensure_ascii=False, indent=1)

if __name__ == "__main__":
    main()
