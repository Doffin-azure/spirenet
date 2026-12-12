import argparse
import json
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "py"))
from spire.train import config_dict, load_config
from spire.experiment_progress import publish_training


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dist", type=Path, required=True)
    parser.add_argument("--duration", type=float, default=300.)
    parser.add_argument("--max-updates", type=int)
    parser.add_argument("--run-name", default="multiobjective-v0115")
    parser.add_argument("--resume", action="store_true")
    parser.add_argument("--resume-from", type=Path)
    parser.add_argument("--permanent-deck-limit", type=int, default=0)
    args = parser.parse_args()
    if Path(args.run_name).name != args.run_name or args.run_name in (".", ".."):
        parser.error("run-name must be a single directory name")
    dist = args.dist.resolve()
    exe = dist / ("SpireHost.exe" if sys.platform == "win32" else "SpireHost")
    subprocess.run([str(exe), "--verify-dist"], check=True)
    runs = ROOT / "runs"
    runs.mkdir(exist_ok=True)
    host_config = runs / f"{args.run_name}-host.toml"
    if args.permanent_deck_limit < 0:
        parser.error("permanent-deck-limit must be nonnegative")
    host_args = ["--permanent-deck-limit", str(args.permanent_deck_limit)] if args.permanent_deck_limit else []
    host_config.write_text(
        "command = " + json.dumps([str(exe), "--serve", *host_args]) + "\n"
        + "vocab = " + json.dumps(str(dist / "vocab/vocab.json")) + "\n"
        + "catalog = " + json.dumps(str(dist / "vocab/catalog.json")) + "\n",
        encoding="utf-8",
    )
    cfg = config_dict(load_config(ROOT / "py/configs/runs/multiobjective-local.toml"))
    cfg.update(run_name=args.run_name, run_root=str(runs), duration_s=args.duration, max_updates=args.max_updates)
    cfg["hosts"]["real_config"] = str(host_config)
    config_file = runs / f"{args.run_name}-training.json"
    config_file.write_text(json.dumps(cfg, indent=2), encoding="utf-8")
    command = [sys.executable, "-B", "-m", "spire.train", "--config", str(config_file)]
    if args.resume or args.resume_from:
        command.append("--resume")
    if args.resume_from:
        command.extend(["--resume-from", str(args.resume_from.resolve(strict=True))])
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    progress_file = "web-progress-resume.json" if args.resume else "web-progress.json"
    process = subprocess.Popen(command, cwd=ROOT / "py")
    while process.poll() is None:
        publish_training(runs / args.run_name, commit, filename=progress_file)
        time.sleep(5)
    publish_training(runs / args.run_name, commit, process.returncode, filename=progress_file)
    return process.returncode


if __name__ == "__main__":
    raise SystemExit(main())
