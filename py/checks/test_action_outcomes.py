from __future__ import annotations

import io
import json
import math
import unittest
from dataclasses import replace
from pathlib import Path

import torch

from spire.action_outcomes import explain_actions, outcome_losses, validate_coefficients
from spire.learner import PPOConfig, _Accum
from spire.model import ModelConfig, SpireNet, checkpoint, from_checkpoint, model_config_dict
from spire.tokenize import Tokenizer
from spire.train import config_dict, load_config
from spire.vocab import Vocab


ROOT = Path(__file__).resolve().parents[2]


class ActionOutcomeTests(unittest.TestCase):
    def test_exact_loss_and_selected_action_gradient(self):
        raw = torch.zeros(2, 3, 3, requires_grad=True)
        actions = torch.tensor([2, 0])
        masks = (torch.ones(2), torch.ones(2), torch.tensor([1., 0.]))
        losses = outcome_losses(raw, actions, torch.tensor([1., 0.]), torch.tensor([0.2, 0.4]),
                                torch.tensor([0.8, float("nan")]), masks, (2., 2., 1.))
        self.assertAlmostEqual(float(losses[0].detach()), ((math.log(2) - 1) ** 2 + math.log(2) ** 2) / 1800, places=6)
        self.assertAlmostEqual(float(losses[1].detach()),
                               ((math.log(2) - 0.2) ** 2 + (math.log(2) - 0.4) ** 2) / 800, places=6)
        self.assertAlmostEqual(float(losses[2].detach()), ((math.log(2) - 0.8) / 5) ** 2, places=6)
        sum(losses).backward()
        self.assertEqual(torch.count_nonzero(raw.grad[0, :2]).item(), 0)
        self.assertEqual(torch.count_nonzero(raw.grad[1, 1:]).item(), 0)
        self.assertEqual(raw.grad[1, 0, 2].item(), 0)
        self.assertTrue(torch.isfinite(raw.grad).all())

    def test_all_censored_targets_have_zero_gradient(self):
        raw = torch.zeros(3, 2, 3, requires_grad=True)
        missing = torch.full((3,), float("nan"))
        masks = (torch.zeros(3),) * 3
        losses = outcome_losses(raw, torch.zeros(3, dtype=torch.long), missing, missing, missing,
                                masks, (1., 1., 1.))
        sum(losses).backward()
        self.assertEqual(float(sum(losses).detach()), 0.)
        self.assertEqual(torch.count_nonzero(raw.grad).item(), 0)

    def test_microbatch_accumulation_and_weighted_masks(self):
        torch.manual_seed(8)
        raw = torch.randn(7, 4, 3, requires_grad=True)
        actions = torch.arange(7) % 4
        target = torch.linspace(0., 1., 7)
        weights = torch.tensor([0., 1., 2., 1., 0., 1., 3.])
        masks = (weights, weights, weights.flip(0))
        den = tuple(m.sum().clamp_min(1) for m in masks)
        full = outcome_losses(raw, actions, target, target, target, masks, den)
        whole_grad, = torch.autograd.grad(sum(full), raw, retain_graph=True)
        parts = []
        for sl in (slice(0, 2), slice(2, 5), slice(5, 7)):
            parts.append(outcome_losses(raw[sl], actions[sl], target[sl], target[sl], target[sl],
                                        tuple(m[sl] for m in masks), den))
        partial = tuple(sum(p[j] for p in parts) for j in range(3))
        part_grad, = torch.autograd.grad(sum(partial), raw)
        torch.testing.assert_close(torch.stack(full), torch.stack(partial))
        torch.testing.assert_close(whole_grad, part_grad)

    def test_config_validation_and_legacy_defaults(self):
        for coef in ((1., 0., 1.), (-1., 1., 1.), (float("nan"), 1., 1.), (1., 1.)):
            with self.assertRaises(ValueError):
                validate_coefficients(coef)
        self.assertNotIn("action_outcome_coef", PPOConfig().to_dict())
        self.assertNotIn("action_outcomes", model_config_dict(ModelConfig()))
        cfg = load_config(ROOT / "py/configs/runs/multiobjective-local.toml")
        self.assertTrue(cfg.hosts.real)
        self.assertTrue(cfg.model.config().action_outcomes)
        self.assertEqual(cfg.actor.actors * cfg.hosts.envs_per_actor, 4)
        self.assertEqual(cfg.ppo.action_outcome_coef, (0.25, 0.1, 0.1))
        self.assertEqual(cfg.ppo.aux_floors, 0.1)
        self.assertEqual(cfg.rewards.floor, 0.01)
        json.dumps(config_dict(cfg), allow_nan=False)
        legacy = load_config(ROOT / "py/configs/runs/S25-silent-4m-ppo.json")
        self.assertFalse(legacy.model.config().action_outcomes)

    def test_actual_model_checkpoint_and_joint_gradient(self):
        # 使用仓库的真实词表；这里只验证网络数学性质，不构造游戏对局。
        tok = Tokenizer(Vocab.load(ROOT / "host/vocab/vocab.json"))
        cfg = ModelConfig(d_model=32, n_layers=1, n_heads=4, d_ff=64, d_id=16, d_cond=16)
        torch.manual_seed(9)
        legacy = SpireNet(tok.layout, cfg)
        torch.manual_seed(9)
        net = SpireNet(tok.layout, replace(cfg, action_outcomes=True))
        for key, tensor in legacy.state_dict().items():
            torch.testing.assert_close(tensor, net.state_dict()[key], rtol=0, atol=0)
        features = torch.linspace(-1., 1., 4 * 32).view(4, 32).requires_grad_()
        raw = net._action_outcomes(features, 2, 2)["action_outcome_raw"]
        losses = outcome_losses(raw, torch.tensor([0, 1]), torch.tensor([1., 0.]), torch.tensor([0.1, 0.2]),
                                torch.tensor([0.2, 0.8]), (torch.ones(2),) * 3, (2.,) * 3)
        for j, loss in enumerate(losses):
            grad, = torch.autograd.grad(loss, features, retain_graph=True)
            self.assertGreater(float(grad.abs().sum()), 0., f"objective {j} must reach shared action features")
        before = raw.detach().clone()
        opt = torch.optim.AdamW(net.parameters(), lr=0.001)
        opt.zero_grad()
        sum(losses).backward()
        opt.step()
        after = net._action_outcomes(features, 2, 2)["action_outcome_raw"]
        self.assertFalse(torch.equal(before, after))
        stream = io.BytesIO()
        torch.save(checkpoint(net), stream)
        stream.seek(0)
        restored = from_checkpoint(torch.load(stream, weights_only=True), tok.layout)
        torch.testing.assert_close(after, restored._action_outcomes(features, 2, 2)["action_outcome_raw"])
        acc = _Accum(torch.device("cpu"))
        acc.add_action_outcomes(losses)
        saved = acc.snapshot()
        acc.reset()
        acc.restore(saved)
        self.assertGreater(float(acc.loss["action_damage"]), 0.)

    def test_explanation_masks_units_and_policy_ranking(self):
        out = {"logits": torch.tensor([[1., 3., -float("inf")]]),
               "action_outcome_raw": torch.tensor([[[2., 12., 1.], [0., 3., -1.], [0., 0., 0.]]])}
        report = explain_actions(out, ["A", "B"], in_combat=False)
        self.assertEqual(report["selected_action"], 1)
        self.assertEqual(len(report["actions"]), 2)
        self.assertIsNone(report["actions"][0]["predicted_combat_rates"]["draw_per_turn"])
        self.assertFalse(report["causal_explanation"])
        self.assertIsNone(report["actions"][1]["predicted_combat_rates"]["block_per_turn"])
        json.dumps(report, allow_nan=False)
        combat = explain_actions(out, ["A", "B"], in_combat=True, selected_action=0, top_k=1)
        self.assertEqual(combat["actions"][0]["action"], 0)
        self.assertAlmostEqual(combat["actions"][0]["predicted_combat_rates"]["block_per_turn"], 12., places=4)
        with self.assertRaises(ValueError):
            explain_actions(out, ["A", "B"], in_combat=True, selected_action=2)
        with self.assertRaises(ValueError):
            explain_actions({"logits": out["logits"]}, ["A", "B"], in_combat=True)

    @unittest.skipUnless(torch.cuda.is_available(), "CUDA unavailable")
    def test_cuda_loss_gradient_and_graph_replay(self):
        torch.manual_seed(1)
        cpu = torch.randn(4, 3, 3, requires_grad=True)
        actions = torch.tensor([0, 1, 2, 1])
        target = torch.tensor([1., 0., 0.5, 0.25])
        masks = (torch.tensor([1., 1., 0., 1.]),) * 3
        expected = sum(outcome_losses(cpu, actions, target, target, target, masks, (3.,) * 3))
        expected.backward()
        gpu = cpu.detach().cuda().requires_grad_()
        ga, gt = actions.cuda(), target.cuda()
        gm = tuple(m.cuda() for m in masks)
        def step():
            gpu.grad.zero_()
            loss = sum(outcome_losses(gpu, ga, gt, gt, gt, gm, (3.,) * 3))
            loss.backward()
            return loss
        gpu.grad = torch.zeros_like(gpu)
        side = torch.cuda.Stream()
        side.wait_stream(torch.cuda.current_stream())
        with torch.cuda.stream(side):
            step()
            step()
        torch.cuda.current_stream().wait_stream(side)
        graph = torch.cuda.CUDAGraph()
        with torch.cuda.graph(graph):
            actual = step()
        graph.replay()
        torch.cuda.synchronize()
        torch.testing.assert_close(actual.cpu(), expected.detach())
        torch.testing.assert_close(gpu.grad.cpu(), cpu.grad)


if __name__ == "__main__":
    unittest.main()
