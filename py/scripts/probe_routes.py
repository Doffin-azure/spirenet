import argparse
from collections import Counter
import hashlib
import json
from pathlib import Path
import shutil
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "py"))
import torch
from spire.actor import wire_to_seed, seed_to_wire
from spire.cycle import CycleBan
from spire.evalpanel import load_policy_net
from spire.host import HostConfig, HostProcess
from spire.schema import ActionCol as A, G, Kind, MapNodeCol as M, Table, ResetFlag, Verb
from spire.tokenize import batch_to
from spire.train import load_config
from spire.victory_inventory import terminal_inventory
from spire.schema import Result
from evaluate_multiobjective import write_json


def summarize(rows):
    result = []
    for act in (None, 0, 1, 2):
        part = [r for r in rows if act is None or r["act"] == act]
        mixed = [r for r in part if "Unknown" in r["options"] and any(t != "Unknown" for t in r["options"])]
        combat = [r for r in mixed if any(t in ("Monster", "Elite") for t in r["options"])]
        result.append(dict(act=act, count=len(part), selected=dict(Counter(r["selected"] for r in part)),
                           mixed_count=len(mixed), mixed_unknown=sum(r["selected"] == "Unknown" for r in mixed),
                           uniform_expected=sum(r["options"].count("Unknown") / len(r["options"]) for r in mixed),
                           combat_count=len(combat), combat_unknown=sum(r["selected"] == "Unknown" for r in combat)))
    return result


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--run", type=Path, required=True)
    parser.add_argument("--dist", type=Path, required=True)
    parser.add_argument("--episodes", type=int, default=30)
    parser.add_argument("--interval", type=int, default=3600)
    parser.add_argument("--once", action="store_true")
    parser.add_argument("--checkpoint", type=Path)
    args = parser.parse_args()
    assert args.episodes > 0 and args.interval >= 60
    assert args.checkpoint is None or args.once, "指定检查点仅用于单批诊断"
    torch.set_num_threads(2)
    cfg = load_config(args.run / "config.json")
    assert cfg.episodes.lineups == (("SILENT", 1.0),) and cfg.episodes.ascensions == ((0, 1.0),)
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    output = args.run / "route-probes"
    output.mkdir(exist_ok=True)
    # 使用独立诊断种子，不读取正式评估结果，也不把诊断轨迹用于训练。
    excluded = set()
    for path in (ROOT / "eval/panels").glob("*.json"):
        data = json.loads(path.read_text())
        if isinstance(data, dict):
            excluded.update(s for s in data.get("seeds", []) if isinstance(s, str))
    seeds = []
    for index in range(args.episodes * 2):
        seed = wire_to_seed(int.from_bytes(hashlib.sha256(f"route-probe-v1-{index}".encode()).digest()[:7], "big"))
        if seed not in excluded:
            seeds.append(seed)
        if len(seeds) == args.episodes:
            break
    assert len(seeds) == args.episodes and len(set(seeds)) == len(seeds)
    total = 0
    last_version = None

    def progress(state, phase):
        write_json(output / "web-progress.json", dict(writer="experiment-progress-v1", state=state,
                   phase=phase, completed=total, total=None, commit=commit,
                   active=[dict(device="cpu", task="路线诊断")] if state == "running" else []))

    try:
        while True:
            started = time.time()
            batch_dir = output / str(time.time_ns())
            batch_dir.mkdir()
            checkpoint = batch_dir / "policy.pt"
            shutil.copyfile(args.checkpoint or args.run / "ckpt/latest.pt", checkpoint)
            net, tok, version, extra = load_policy_net(checkpoint, device="cpu")
            if version == last_version:
                checkpoint.unlink()
            else:
                last_version = version
                torch.manual_seed(20261211)
                rows, games = [], []
                report = dict(version=version, checkpoint_sha256=hashlib.sha256(checkpoint.read_bytes()).hexdigest(),
                              started=started, commit=commit, policy="EMA / temperature 1", expected_episodes=len(seeds),
                              source="独立 CPU 诊断对局；不属于训练对局", seeds=seeds)

                def publish(state):
                    report.update(state=state, updated=time.time(), episodes=len(games), groups=summarize(rows))
                    write_json(batch_dir / "result.json", report)
                    write_json(args.run / "route-monitor.json", report)
                    progress("running", f"模型 {version}：路线诊断 {len(games)}/{len(seeds)}")

                exe = args.dist / ("SpireHost.exe" if sys.platform == "win32" else "SpireHost")
                host = HostProcess(HostConfig(command=(str(exe), "--serve"), transport="stdio",
                                   expected_hashes=(extra["vocab_hash"], extra["catalog_hash"]),
                                   step_timeout=60., reset_timeout=120.))
                publish("running")
                try:
                    for seed in seeds:
                        frame = host.reset(seed_to_wire(seed), [tok.vocab.id("character", "SILENT")], ascension=0,
                                           flags=cfg.actor.reset_flags & ~int(ResetFlag.HIDDEN))
                        cycle = CycleBan(tok.vocab, commit_select=tok.config.commit_select, mode=tok.config.rules_mode,
                                         mask_dominated_potion_discard=tok.config.mask_dominated_potion_discard,
                                         mask_reward_relic_before_card=tok.config.mask_reward_relic_before_card)
                        decisions = 0
                        while not frame.is_terminal and decisions < cfg.actor.max_episode_decisions:
                            sample = tok.encode(frame)
                            if tok.config.cycle_ban:
                                cycle.observe(frame, sample)
                            with torch.inference_mode():
                                logits = net(batch_to(tok.collate([sample]), torch.device("cpu")))["logits"][0]
                                action = int(torch.multinomial(logits.softmax(-1), 1))
                            # 地图界面也允许使用或丢弃药水，这些操作不计为选路。
                            if int(frame.glob[G.KIND]) == Kind.MAP and int(frame.table(Table.ACTIONS)[action, A.VERB]) == Verb.TRAVEL:
                                actions, nodes = frame.table(Table.ACTIONS), frame.table(Table.MAP_NODES)
                                legal = [i for i, a in enumerate(actions) if int(a[A.VERB]) == Verb.TRAVEL and int(a[A.SRC_TABLE]) == Table.MAP_NODES and torch.isfinite(logits[i])]
                                assert action in legal
                                names = tok.vocab["enum:MapPointType"].entries
                                options = [names[int(nodes[int(actions[i, A.SRC_ROW]), M.POINT_TYPE])] for i in legal]
                                row = dict(seed=seed, step=decisions, act=int(frame.glob[G.ACT_INDEX]),
                                           floor=int(frame.glob[G.TOTAL_FLOOR]), options=options,
                                           selected=options[legal.index(action)])
                                rows.append(row)
                                with (batch_dir / "routes.jsonl").open("a", encoding="utf-8") as stream:
                                    stream.write(json.dumps(row) + "\n")
                            if tok.config.cycle_ban:
                                cycle.record(frame, action)
                            frame = host.step(action)
                            decisions += 1
                        game = dict(seed=seed, terminal=bool(frame.is_terminal), result=int(frame.result),
                                    floor=int(frame.glob[G.TOTAL_FLOOR]))
                        games.append(game)
                        if frame.is_terminal and frame.result == Result.WIN:
                            game["victory_inventory"] = terminal_inventory(frame, tok.vocab)
                            game["version"] = version
                        with (batch_dir / "episodes.jsonl").open("a", encoding="utf-8") as stream:
                            stream.write(json.dumps(game) + "\n")
                        total += 1
                        publish("running")
                    publish("finished")
                finally:
                    host.close()
                checkpoint.unlink()
            if args.once:
                break
            while time.time() - started < args.interval:
                plan = json.loads((args.run / "duration-plan.json").read_text())
                if plan.get("stage") != "training":
                    progress("finished", "训练结束，路线诊断停止")
                    return
                progress("running", "等待下一次检查点诊断")
                time.sleep(30)
        progress("finished", "路线诊断完成")
    except BaseException as error:
        if "report" in locals():
            report.update(state="failed", updated=time.time(), error=str(error))
            write_json(batch_dir / "result.json", report)
            write_json(args.run / "route-monitor.json", report)
        progress("failed", "路线诊断失败，请检查日志")
        raise


if __name__ == "__main__":
    main()
