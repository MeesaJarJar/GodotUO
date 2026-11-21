"""CLI for the one-time DLSS5 static-art bake.

    python tools\\dlss5_bake\\run.py count
    python tools\\dlss5_bake\\run.py bake [--limit N] [--ids 0x1117,4375] [--force]
    python tools\\dlss5_bake\\run.py verify
    python tools\\dlss5_bake\\run.py report

Offline only. The client never runs inference; it just draws the PNGs written
under <override_root>/DLSS/Statics. See tools/dlss5_bake/README.md.
"""

from __future__ import annotations

import argparse
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
TOOLS = HERE.parent
if str(HERE) not in sys.path:
    sys.path.insert(0, str(HERE))
if str(TOOLS) not in sys.path:
    sys.path.insert(0, str(TOOLS))

from guo import config as guo_config  # noqa: E402

import art_dump  # noqa: E402
import bake as bake_mod  # noqa: E402
import report as report_mod  # noqa: E402
import verify as verify_mod  # noqa: E402
from dlss5_engine import doctor  # noqa: E402


def parse_ids(text: str) -> list[int]:
    ids: list[int] = []
    for token in text.replace(",", " ").split():
        value = int(token, 0)
        if not 0 <= value <= 0xFFFF:
            raise argparse.ArgumentTypeError(f"{token} is not a static graphic id")
        ids.append(value)
    return ids


def main(argv: list[str] | None = None) -> int:
    cfg = guo_config.load_config()
    parser = argparse.ArgumentParser(prog="dlss5_bake", description=__doc__,
                                     formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--out", help="override root (default: GUO_ART_OVERRIDE, else %%APPDATA%%/GUO/overrides)")
    sub = parser.add_subparsers(dest="command", required=True)

    sub.add_parser("count", help="count every stored static sprite")

    bake_parser = sub.add_parser("bake", help="bake statics into PNG overrides")
    bake_parser.add_argument("--limit", type=int, help="stop after this many sprites")
    bake_parser.add_argument("--ids", type=parse_ids, help="only these ids (hex or decimal, comma separated)")
    bake_parser.add_argument("--force", action="store_true", help="re-bake even when the manifest matches")
    bake_parser.add_argument("--device", default="cuda", help="torch device (default cuda)")
    bake_parser.add_argument("--precision", default="fast", choices=("fast", "reference"))
    bake_parser.add_argument("--weights", help="dlssnr-weights-logical.safetensors")
    bake_parser.add_argument("--src", help="folder holding comfyui-dlss5-pre-rtx and dlss5-standalone")
    bake_parser.add_argument("--quiet", action="store_true")

    sub.add_parser("verify", help="prove every baked PNG is same-size and alpha-identical")
    report_parser = sub.add_parser("report", help="write an A/B contact sheet and bake_report.json")
    report_parser.add_argument("--report-out", help="folder for the report (default: build/dlss5_bake)")

    args = parser.parse_args(argv)

    if args.command == "count":
        print(f"{art_dump.count_statics(cfg)} static sprite(s) in {cfg.client_data}")
        return 0

    if args.command == "bake":
        problems = doctor(cfg)
        if problems:
            print("cannot bake:", file=sys.stderr)
            for problem in problems:
                print(f"  - {problem}", file=sys.stderr)
            print("See tools/dlss5_bake/README.md and launchers/pipeline/06_dlss5_bake.bat.", file=sys.stderr)
            return 2
        result = bake_mod.bake(
            cfg,
            limit=args.limit,
            ids=args.ids,
            force=args.force,
            out=args.out,
            device=args.device,
            weights=args.weights,
            src=args.src,
            quiet=args.quiet,
        )
        print(json_dumps(result))
        return 0 if result["failed"] == 0 else 1

    if args.command == "verify":
        result = verify_mod.verify(cfg, out=args.out)
        print(json_dumps(result))
        return 0 if result["failures"] == 0 else 1

    result = report_mod.build_report(cfg, out=args.out, report_out=args.report_out)
    print(json_dumps(result))
    return 0


def json_dumps(value) -> str:
    import json

    return json.dumps(value, indent=2, sort_keys=True)


if __name__ == "__main__":
    raise SystemExit(main())
