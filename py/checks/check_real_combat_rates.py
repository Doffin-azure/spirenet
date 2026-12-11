import argparse
import json
import random
import sys
from pathlib import Path

import numpy as np

ROOT = Path(__file__).resolve().parents[2]
sys.path.insert(0, str(ROOT / "py"))
from spire.host import HostConfig, HostProcess
from spire.proto import frame_problems
from spire.rewards import RoomIds, episode_targets, frame_facts
from spire.schema import Result
from spire.vocab import Vocab, Catalog


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--dist", type=Path, required=True)
    parser.add_argument("--episodes", type=int, default=5)
    args = parser.parse_args()
    dist = args.dist.resolve()
    vocab = Vocab.load(dist / "vocab/vocab.json")
    catalog = Catalog.load(dist / "vocab/catalog.json", vocab)
    exe = dist / ("SpireHost.exe" if sys.platform == "win32" else "SpireHost")
    host = HostProcess(HostConfig(command=(str(exe), "--serve"), transport="stdio",
                                  expected_hashes=(vocab.hash, catalog.hash), step_timeout=60., reset_timeout=120.))
    rng = random.Random(20261211)
    records = []
    labeled = 0
    totals = np.zeros(3)
    try:
        for episode in range(args.episodes):
            frame = host.reset(20261211 + episode, [vocab.id("character", "SILENT")], ascension=0)
            facts = []
            while True:
                problems = frame_problems(frame)
                if problems:
                    raise AssertionError(problems)
                fact = frame_facts(frame)
                assert fact.outcomes_version == 1
                facts.append(fact)
                if frame.is_terminal:
                    break
                frame = host.step(rng.randrange(frame.n_actions))
            assert frame.result != Result.ABORTED
            target = episode_targets(facts, RoomIds.from_vocab(vocab))
            valid = target.combat_rates_mask
            assert np.isfinite(target.combat_rates).all() and (target.combat_rates >= 0).all()
            labeled += int(valid.sum())
            totals += target.combat_rates[valid].sum(axis=0)
            records.append({"facts": [f._asdict() for f in facts], "labels": int(valid.sum())})
    finally:
        host.close()
    assert labeled > 0 and (totals > 0).all(), (labeled, totals)
    output = ROOT / "runs/combat-rates-real.json"
    output.write_text(json.dumps(records), encoding="utf-8")
    print(json.dumps({"episodes": args.episodes, "labeled_actions": labeled,
                      "mean_rates": (totals / labeled).tolist(), "records": str(output)}))


if __name__ == "__main__":
    main()
