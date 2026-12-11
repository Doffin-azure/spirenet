import argparse
import hashlib
import json
import shutil
import subprocess
import sys
import time
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "py"))
from spire.experiment_progress import publish_training
from spire.training_monitor import read_json, read_rows


def atomic_json(path, value):
    temporary = path.with_suffix(".json.tmp")
    temporary.write_text(json.dumps(value, ensure_ascii=False) + "\n", encoding="utf-8")
    temporary.replace(path)


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--run", type=Path, required=True)
    parser.add_argument("--dist", type=Path, required=True)
    parser.add_argument("--first-exit", type=Path, required=True)
    parser.add_argument("--total-duration", type=float, default=86400.)
    parser.add_argument("--first-eval", type=Path, required=True)
    parser.add_argument("--final-eval", type=Path, required=True)
    parser.add_argument("--eval-episodes", type=int, default=100)
    args = parser.parse_args()
    run, dist = args.run.resolve(), args.dist.resolve()
    assert run.parent == ROOT / "runs"
    assert args.total_duration > 0
    plan_path = run / "duration-plan.json"
    assert not plan_path.exists(), "continuation already registered; inspect it before restarting"
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    plan = dict(total_duration_s=args.total_duration, stage="waiting_first_segment", commit=commit)

    def publish(stage=None):
        if stage:
            plan["stage"] = stage
            atomic_json(plan_path, plan)
        publish_training(run, commit, filename="web-progress-day.json")

    def snapshot(label):
        target = run / "ckpt" / f"{label}.pt"
        assert not target.exists()
        shutil.copyfile(run / "ckpt/latest.pt", target)
        with target.open("rb") as stream:
            digest = hashlib.file_digest(stream, "sha256").hexdigest()
        atomic_json(run / f"{label}-receipt.json", dict(sha256=digest, checkpoint=target.name,
                    state=read_json(run / "train_state.json"), commit=commit))
        return target

    def evaluate(checkpoint, config, output):
        log = (ROOT / "runs" / f"{output.name}.log").open("w", encoding="utf-8")
        command = [sys.executable, "-B", str(ROOT / "py/scripts/evaluate_multiobjective.py"),
                   "--config", str(config), "--dist", str(dist), "--checkpoint", str(checkpoint),
                   "--output", str(output.resolve()), "--device", "cpu", "--episodes", str(args.eval_episodes)]
        process = subprocess.Popen(command, cwd=ROOT, stdout=log, stderr=subprocess.STDOUT)
        log.close()
        return process

    try:
        publish("waiting_first_segment")
        while not args.first_exit.exists():
            time.sleep(10)
            publish()
        assert int(args.first_exit.read_text()) == 0, "first training segment failed"
        events = [m for m in read_rows(run / "metrics.jsonl") if m.get("what") == "stop"]
        assert events[-1]["reason"] == "duration" and events[-1]["code"] == 0
        first = snapshot("first-hour")
        first_config = run / "first-hour-config.json"
        shutil.copyfile(run / "config.json", first_config)
        first_eval = evaluate(first, first_config, args.first_eval)
        remaining = args.total_duration - read_json(run / "train_state.json")["elapsed"]
        assert remaining > 0, "requested duration already reached"
        plan["resume_duration_s"] = remaining
        publish("training")
        with (run / "continuation-train.log").open("w", encoding="utf-8") as log:
            process = subprocess.Popen([sys.executable, "-B", str(ROOT / "py/scripts/train_multiobjective.py"),
                         "--dist", str(dist), "--duration", str(remaining), "--run-name", run.name, "--resume"],
                         cwd=ROOT, stdout=log, stderr=subprocess.STDOUT)
            while process.poll() is None:
                publish()
                if first_eval is not None and first_eval.poll() is not None:
                    plan["first_eval_exit_code"] = first_eval.returncode
                    atomic_json(plan_path, plan)
                    if first_eval.returncode == 0:
                        shutil.copyfile(args.first_eval / "result.json", run / "monitor-eval.json")
                    first_eval = None
                time.sleep(10)
            atomic_json(run / "continuation-exit.json", dict(code=process.returncode))
            assert process.returncode == 0, "continued training failed"
        events = [m for m in read_rows(run / "metrics.jsonl") if m.get("what") == "stop"]
        assert events[-1]["reason"] == "duration"
        assert read_json(run / "train_state.json")["elapsed"] >= args.total_duration - 1
        final = snapshot("final-day")
        publish("evaluating")
        final_eval = evaluate(final, run / "config.json", args.final_eval)
        while final_eval.poll() is None:
            publish()
            time.sleep(10)
        assert final_eval.returncode == 0, "final evaluation failed"
        shutil.copyfile(args.final_eval / "result.json", run / "monitor-eval.json")
        publish("done")
        atomic_json(run / "day-exit.json", dict(code=0, checkpoint=str(final), commit=commit))
    except BaseException as error:
        plan["error"] = str(error)
        publish("failed")
        raise


if __name__ == "__main__":
    main()
