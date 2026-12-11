import json
import os
from pathlib import Path

from .training_monitor import snapshot


def publish_training(run, commit, exit_code=None, filename="web-progress.json"):
    root = Path(run)
    if not root.is_dir():
        return
    data = snapshot(root)
    state = {"pending": "waiting", "running": "running", "completed": "finished",
             "failed": "failed", "stopped": "paused", "stale": "waiting"}[data["status"]]
    if exit_code is not None and exit_code != 0:
        state = "failed"
    phase = "训练" if state == "running" else data["message"]
    remaining = data.get("remaining")
    message = f"已采样 {data.get('samples', 0)} 条，完成 {data['episodes']} 局"
    if remaining is not None and state == "running":
        message += f"；距配置时限约 {int(remaining)} 秒"
    # 固定时长训练的更新总数未知，不用经过时间推算任务完成百分比。
    progress = dict(writer="experiment-progress-v1", state=state, phase=phase,
                    completed=int(data.get("updates", 0)), total=None,
                    active=[{"device": os.environ.get("CUDA_VISIBLE_DEVICES", "cuda"),
                             "task": "多目标 PPO"}] if state == "running" else [],
                    message=message, commit=commit)
    target = root / filename
    temporary = target.with_suffix(".json.tmp")
    temporary.write_text(json.dumps(progress, ensure_ascii=False, allow_nan=False) + "\n", encoding="utf-8")
    temporary.replace(target)
