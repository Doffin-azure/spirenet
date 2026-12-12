import argparse
import json
import subprocess
import sys
import time
import tomllib
from pathlib import Path

import numpy as np
import torch

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "py"))
from spire.action_outcomes import predictions
from spire.actor import seed_to_wire
from spire.cycle import CycleBan
from spire.evalpanel import load_policy_net
from spire.host import HostConfig, HostProcess
from spire.proto import frame_problems
from spire.rewards import RoomIds, episode_targets, frame_facts
from spire.schema import Result, ResetFlag
from spire.tokenize import Tokenizer, batch_to
from spire.train import build_net, load_config, load_vocab
from spire.training_monitor import interval
from spire.victory_inventory import terminal_inventory


NAMES = ("damage_per_turn", "block_per_turn", "draw_per_turn", "floors_left", "hp_post", "win_probability")


def write_json(path, data):
    temporary = path.with_suffix(path.suffix + ".tmp")
    temporary.write_text(json.dumps(data, ensure_ascii=False, allow_nan=False) + "\n", encoding="utf-8")
    temporary.replace(path)


def initial_model(cfg, tok, catalog, device):
    torch.manual_seed(cfg.seed)
    return build_net(cfg, tok, catalog).to(device).eval()


def prediction_row(out, action, floors_scale):
    return [*predictions(out["action_outcome_raw"])[0, action].float().cpu().tolist(),
            float(out["floors_pred"][0]) * floors_scale, float(out["hp_pred"][0]),
            float(out["pwin_logit"][0].sigmoid())]


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--config", type=Path, required=True)
    parser.add_argument("--dist", type=Path, required=True)
    parser.add_argument("--checkpoint", type=Path)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--device", default="cuda:0")
    parser.add_argument("--episodes", type=int, default=100)
    parser.add_argument("--observe-poison", action="store_true")
    args = parser.parse_args()
    cfg = load_config(args.config)
    # 此评估器明确支持当前单人、无历史的配置，避免静默漏掉策略输入。
    assert cfg.episodes.lineups == (("SILENT", 1.0),)
    assert cfg.episodes.ascensions == ((0, 1.0),)
    assert not cfg.tokenizer.public_history and not cfg.tokenizer.removal_rule
    assert cfg.ppo.critic is None
    vocab, catalog = load_vocab(cfg)
    tok = Tokenizer(vocab, cfg.tokenizer)
    device = torch.device(args.device)
    initial = initial_model(cfg, tok, catalog, device)
    net, version = initial, 0
    if args.checkpoint:
        net, saved_tok, version, _ = load_policy_net(args.checkpoint, device=args.device)
        assert saved_tok.config == tok.config
    output = args.output.resolve()
    output.mkdir(parents=True, exist_ok=False)
    commit = subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=ROOT, text=True).strip()
    panel = json.loads((ROOT / "eval/panels/multiobjective-hour-a0-20261211.json").read_text())
    assert 0 < args.episodes <= len(panel["seeds"])
    seeds = panel["seeds"][:args.episodes]
    rows = []
    sums = {name: np.zeros((6, 4), dtype=np.float64) for name in ("policy", "initial_same_states")}
    started = time.time()

    def progress(state):
        write_json(output / "web-progress.json", dict(writer="experiment-progress-v1", state=state,
                   phase="固定种子评估", completed=len(rows), total=len(seeds), commit=commit,
                   active=[{"device": str(device), "task": "真实对局及预测误差"}] if state == "running" else [],
                   message="每个种子完成后计数；初始模型在相同状态与动作上的误差同时记录"))

    dist = args.dist.resolve()
    exe = dist / ("SpireHost.exe" if sys.platform == "win32" else "SpireHost")
    subprocess.run([str(exe), "--verify-dist"], check=True, stdout=subprocess.DEVNULL)
    saved_command = tomllib.loads(Path(cfg.hosts.real_config).read_text(encoding="utf-8"))["command"]
    host_args = []
    if "--permanent-deck-limit" in saved_command:
        host_args = ["--permanent-deck-limit", str(int(saved_command[saved_command.index("--permanent-deck-limit") + 1]))]
    host = HostProcess(HostConfig(command=(str(exe), "--serve", *host_args), transport="stdio",
                                  expected_hashes=(vocab.hash, catalog.hash), step_timeout=60., reset_timeout=120.))
    rooms = RoomIds.from_vocab(vocab)
    progress("running")
    try:
        for seed in seeds:
            frame = host.reset(seed_to_wire(seed), [vocab.id("character", "SILENT")], ascension=0,
                               flags=cfg.actor.reset_flags & ~int(ResetFlag.HIDDEN))
            cycle = CycleBan(vocab, commit_select=tok.config.commit_select, mode=tok.config.rules_mode,
                             mask_dominated_potion_discard=tok.config.mask_dominated_potion_discard,
                             mask_reward_relic_before_card=tok.config.mask_reward_relic_before_card)
            facts, predicted, reference = [], [], []
            while not frame.is_terminal and len(predicted) < cfg.actor.max_episode_decisions:
                assert not frame_problems(frame), frame_problems(frame)
                facts.append(frame_facts(frame, observe_poison=args.observe_poison))
                sample = tok.encode(frame)
                if tok.config.cycle_ban:
                    cycle.observe(frame, sample)
                batch = batch_to(tok.collate([sample]), device)
                with torch.inference_mode(), torch.autocast(device.type, dtype=torch.bfloat16, enabled=device.type == "cuda"):
                    out = net(batch)
                    action = int(out["logits"][0].argmax())
                    predicted.append(prediction_row(out, action, cfg.ppo.floors_scale))
                    ref = out if net is initial else initial(batch)
                    reference.append(prediction_row(ref, action, cfg.ppo.floors_scale))
                if tok.config.cycle_ban:
                    cycle.record(frame, action)
                frame = host.step(action)
                if len(predicted) % 100 == 0:
                    progress("running")
            if frame.is_terminal:
                facts.append(frame_facts(frame, observe_poison=args.observe_poison))
            assert predicted, "episode contains no decisions"
            target = episode_targets(facts, rooms, cfg.rewards)
            n = len(predicted)
            actual = np.column_stack((target.combat_rates,
                      target.floors_left if target.floors_left is not None else np.zeros(n),
                      target.hp_post, np.full(n, target.win if target.win is not None else 0.)))
            masks = np.column_stack((np.repeat(target.combat_rates_mask[:, None], 3, axis=1),
                      np.full(n, target.floors_left is not None), target.hp_mask, np.full(n, target.win is not None)))
            for name, values in (("policy", predicted), ("initial_same_states", reference)):
                values = np.asarray(values)
                assert np.isfinite(values).all()
                for j in range(6):
                    y, p = actual[masks[:, j], j], values[masks[:, j], j]
                    assert np.isfinite(y).all()
                    sums[name][j] += [len(y), np.abs(p - y).sum(), np.square(p - y).sum(), y.sum()]
            record = dict(seed=seed, win=bool(frame.is_terminal and frame.result == Result.WIN),
                          terminal=bool(frame.is_terminal), result=int(frame.result),
                          floor=frame_facts(frame).total_floor, decisions=n,
                          terminal_reason=frame_facts(frame).terminal_reason)
            if args.observe_poison:
                record["poison_floors"] = len({f.total_floor for f in facts if f.poisoned_enemy})
            rows.append(record)
            if record["win"]:
                record["victory_inventory"] = terminal_inventory(frame, vocab)
                record["version"] = version
            with (output / "episodes.jsonl").open("a", encoding="utf-8") as stream:
                stream.write(json.dumps(record) + "\n")
            progress("running")
            print(json.dumps({"completed": len(rows), "total": len(seeds), "wins": sum(r["win"] for r in rows)}), flush=True)
        metrics = {group: {name: {"count": int(s[0]), "mae": s[1] / s[0] if s[0] else None,
                         "mse": s[2] / s[0] if s[0] else None, "target_mean": s[3] / s[0] if s[0] else None}
                         for name, s in zip(NAMES, values)} for group, values in sums.items()}
        wins = sum(r["win"] for r in rows)
        report = dict(wins=wins, episodes=len(rows), win_rate=wins / len(rows),
                      victories=[r for r in rows if r["win"]],
                      win_interval=interval(wins, len(rows)), mean_floor=float(np.mean([r["floor"] for r in rows])),
                      predictions=metrics, policy="initial greedy" if args.checkpoint is None else "EMA greedy",
                      version=version, seconds=time.time() - started, commit=commit,
                      checkpoint=str(args.checkpoint) if args.checkpoint else None,
                      label="100 个固定留出种子" if len(rows) == 100 else f"{len(rows)} 个检查种子")
        write_json(output / "result.json", report)
        progress("finished")
    except BaseException:
        progress("failed")
        raise
    finally:
        host.close()


if __name__ == "__main__":
    main()
