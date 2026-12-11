import argparse
import json
import subprocess
import sys
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "py"))
from spire.train import config_dict, load_config


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dist", type=Path, required=True)
    parser.add_argument("--duration", type=float, default=300.)
    parser.add_argument("--max-updates", type=int)
    parser.add_argument("--run-name", default="multiobjective-v0115")
    parser.add_argument("--resume", action="store_true")
    args = parser.parse_args()
    dist = args.dist.resolve()
    exe = dist / ("SpireHost.exe" if sys.platform == "win32" else "SpireHost")
    subprocess.run([str(exe), "--verify-dist"], check=True)
    runs = ROOT / "runs"
    runs.mkdir(exist_ok=True)
    host_config = runs / "local-host.toml"
    host_config.write_text(
        "command = " + json.dumps([str(exe), "--serve"]) + "\n"
        + "vocab = " + json.dumps(str(dist / "vocab/vocab.json")) + "\n"
        + "catalog = " + json.dumps(str(dist / "vocab/catalog.json")) + "\n",
        encoding="utf-8",
    )
    cfg = config_dict(load_config(ROOT / "py/configs/runs/multiobjective-local.toml"))
    cfg.update(run_name=args.run_name, run_root=str(runs), duration_s=args.duration, max_updates=args.max_updates)
    cfg["hosts"]["real_config"] = str(host_config)
    config_file = runs / "local-training.json"
    config_file.write_text(json.dumps(cfg, indent=2), encoding="utf-8")
    command = [sys.executable, "-B", "-m", "spire.train", "--config", str(config_file)]
    if args.resume:
        command.append("--resume")
    return subprocess.call(command, cwd=ROOT / "py")


if __name__ == "__main__":
    raise SystemExit(main())
