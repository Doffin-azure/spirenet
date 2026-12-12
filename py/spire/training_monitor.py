import argparse
import json
import math
import shlex
import subprocess
import threading
import time
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from pathlib import Path


ASSETS = Path(__file__).with_name("monitor_web")
LOSSES = {"loss_action_damage": "每回合伤害", "loss_action_block": "每回合格挡",
          "loss_action_draw": "每回合抽牌", "loss_floors": "剩余楼层",
          "loss_win": "通关概率", "loss_hp": "战后血量"}


def read_json(path):
    if not path.exists():
        return {}
    return json.loads(path.read_text(encoding="utf-8"))


def read_rows(path):
    if not path.exists():
        return []
    lines = path.read_text(encoding="utf-8").splitlines(keepends=True)
    # 写入中的最后一行等待下次刷新；完整行解析失败则报错。
    return [json.loads(line) for line in lines if line.endswith("\n") and line.strip()]


def interval(wins, count):
    if not count:
        return None
    z, p = 1.959963984540054, wins / count
    den = 1 + z * z / count
    mid = (p + z * z / (2 * count)) / den
    half = z * math.sqrt(p * (1 - p) / count + z * z / (4 * count * count)) / den
    return [max(0, mid - half), min(1, mid + half)]


def snapshot(run=None):
    now = time.time()
    if run is None or not Path(run).is_dir():
        return {"status": "pending", "message": "等待连接远程训练任务", "observed_at": now,
                "duration": 3600, "elapsed": 0, "remaining": None, "progress": 0,
                "losses": [], "history": [], "episodes": 0, "wins": 0, "win_rate": None,
                "eval": None, "updates": 0, "samples": 0, "last_update": None}
    root = Path(run)
    cfg = read_json(root / "config.json")
    state = read_json(root / "train_state.json")
    metrics = read_rows(root / "metrics.jsonl")
    episodes = [e for e in read_rows(root / "episodes.jsonl") if e.get("result") != "shutdown"]
    learner = [m for m in metrics if m.get("kind") == "learner"]
    lifecycle = [m for m in metrics if m.get("kind") == "event" and m.get("what") in ("start", "stop")]
    last = lifecycle[-1] if lifecycle else {}
    latest = max([state, *metrics], key=lambda m: m.get("t", 0))
    stamp = latest.get("t")
    stopped = last.get("what") == "stop"
    starts = [m for m in lifecycle if m.get("what") == "start"]
    offset = float(starts[-1].get("elapsed", 0)) if starts else 0
    plan = read_json(root / "duration-plan.json")
    duration = plan.get("total_duration_s") or (offset + (cfg.get("duration_s") or 3600))
    elapsed = max(0, float(latest.get("elapsed", state.get("elapsed", 0))))
    fresh = stamp is not None and now - stamp <= 90
    status = "running" if fresh else "stale"
    message = "训练进行中" if fresh else "日志超过 90 秒未更新，请检查任务状态"
    if not metrics:
        status, message = "pending", "等待训练进程写入日志"
    if stopped:
        complete = last.get("code", 0) == 0 and last.get("reason") == "duration" and elapsed >= duration - 1
        status = "completed" if complete else ("failed" if last.get("code", 0) else "stopped")
        message = {"completed": "训练时段已完成", "failed": "训练异常退出", "stopped": "训练已停止"}[status]
    if stopped and status == "stopped" and plan.get("stage") in ("waiting_first_segment", "training") and last.get("reason") == "duration":
        status, message = "pending", "首段训练已完成，等待检查点续训"
    if plan.get("stage") == "failed":
        status, message = "failed", "续训或评估失败，请检查控制器日志"
    if status == "running":
        elapsed += max(0, now - stamp)
    remaining = max(0, duration - elapsed) if status == "running" else (0 if status == "completed" else None)
    wins = sum(e.get("result") == "win" for e in episodes)
    recent = episodes[-100:]
    losses = []
    for key, label in LOSSES.items():
        values = [float(m[key]) for m in learner if isinstance(m.get(key), (int, float)) and math.isfinite(m[key])]
        losses.append({"key": key, "label": label, "latest": values[-1] if values else None,
                       "first_mean": sum(values[:20]) / len(values[:20]) if values else None,
                       "recent_mean": sum(values[-20:]) / len(values[-20:]) if values else None})
    history = [{"elapsed": m.get("elapsed", 0), **{k: m.get(k) for k in LOSSES}} for m in learner]
    stride = max(1, math.ceil(len(history) / 400))
    history = history[::stride] + (history[-1:] if stride > 1 else [])
    evaluation = read_json(root / "monitor-eval.json") or None
    victories = [dict(e, source="training") for e in episodes if e.get("result") == "win"]
    if evaluation:
        victories.extend(dict(e, source="evaluation") for e in evaluation.get("victories", []))
    for path in sorted((root / "route-probes").glob("*/episodes.jsonl")):
        victories.extend(dict(e, source="route_probe", batch=path.parent.name)
                         for e in read_rows(path) if e.get("terminal") and e.get("result") == 1)
    for path in sorted((root / "victory-checks").glob("*/episodes.jsonl")):
        victories.extend({**{k: v for k, v in e.items() if not k.startswith("raw_")},
                          "source": "recording_check", "batch": path.parent.name}
                         for e in read_rows(path) if e.get("win") is True)
    return {"status": status, "message": message, "run": root.name, "observed_at": now,
            "duration": duration, "elapsed": elapsed, "remaining": remaining,
            "eta": now + remaining if remaining is not None and status == "running" else None,
            "progress": min(1, elapsed / duration), "last_update": stamp,
            "updates": max(state.get("updates", 0), learner[-1].get("updates", 0) if learner else 0),
            "samples": max(state.get("samples_seen", 0), learner[-1].get("samples_seen", 0) if learner else 0),
            "episodes": len(episodes), "wins": wins, "win_rate": wins / len(episodes) if episodes else None,
            "win_interval": interval(wins, len(episodes)), "recent_count": len(recent),
            "recent_win_rate": sum(e.get("result") == "win" for e in recent) / len(recent) if recent else None,
            "losses": losses, "history": history, "eval": evaluation,
            "routes": read_json(root / "route-monitor.json") or None,
            "victories": victories,
            "errors": {k: state.get(k, 0) for k in ("crashes", "timeouts", "aborted", "lost")}}


class Source:
    def __init__(self, args):
        self.args, self.lock, self.updated, self.data = args, threading.Lock(), 0, None

    def read(self):
        with self.lock:
            if time.monotonic() - self.updated < 4 and self.data is not None:
                return self.data
            if self.args.ssh:
                command = shlex.join(["python3", self.args.remote_script, "--snapshot", "--run", self.args.run])
                result = subprocess.run(["ssh", "-o", "BatchMode=yes", "-o", "ConnectTimeout=8",
                                         self.args.ssh, command], capture_output=True, text=True,
                                        encoding="utf-8", timeout=15, check=True)
                data = json.loads(result.stdout)
                data["source"] = self.args.ssh
            else:
                data = snapshot(self.args.run)
                data["source"] = "等待远程服务器" if not self.args.run else "本机日志（只读）"
            self.data, self.updated = data, time.monotonic()
            return data


def serve(args):
    source = Source(args)

    class Handler(BaseHTTPRequestHandler):
        def do_GET(self):
            route = self.path.split("?", 1)[0]
            if route == "/api/status":
                try:
                    data = json.dumps(source.read(), ensure_ascii=False, allow_nan=False).encode()
                except (OSError, ValueError, subprocess.SubprocessError):
                    self.respond(503, "application/json", b'{"error":"source_unavailable"}')
                    return
                self.respond(200, "application/json; charset=utf-8", data)
                return
            files = {"/": ("index.html", "text/html"), "/app.js": ("app.js", "text/javascript"),
                     "/style.css": ("style.css", "text/css")}
            if route not in files:
                self.respond(404, "text/plain", b"Not found")
                return
            name, mime = files[route]
            self.respond(200, mime + "; charset=utf-8", (ASSETS / name).read_bytes())

        def respond(self, code, mime, data):
            self.send_response(code)
            self.send_header("Content-Type", mime)
            self.send_header("Content-Length", str(len(data)))
            self.send_header("Cache-Control", "no-store")
            self.send_header("X-Content-Type-Options", "nosniff")
            self.end_headers()
            self.wfile.write(data)

        def log_message(self, *args):
            pass

    server = ThreadingHTTPServer(("127.0.0.1", args.port), Handler)
    print(f"http://127.0.0.1:{args.port}", flush=True)
    server.serve_forever()


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--run")
    parser.add_argument("--ssh")
    parser.add_argument("--remote-script")
    parser.add_argument("--port", type=int, default=8765)
    parser.add_argument("--snapshot", action="store_true")
    args = parser.parse_args()
    if args.ssh and (not args.run or not args.remote_script):
        parser.error("--ssh requires --run and --remote-script")
    if args.snapshot:
        print(json.dumps(snapshot(args.run), ensure_ascii=False, allow_nan=False))
    else:
        serve(args)


if __name__ == "__main__":
    main()
