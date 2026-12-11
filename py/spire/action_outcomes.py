from __future__ import annotations

import math
from typing import Mapping, Sequence

import torch
import torch.nn.functional as F
from torch import Tensor


OBJECTIVES = ("win", "floors", "combat_hp")


def validate_coefficients(coef: Sequence[float]) -> None:
    if len(coef) != 3 or not all(math.isfinite(c) and c >= 0 for c in coef):
        raise ValueError("action_outcome_coef requires three finite nonnegative coefficients")
    if any(coef) and not all(c > 0 for c in coef):
        raise ValueError("enable all three action objectives together, or disable all three")


def predictions(raw: Tensor) -> Tensor:
    return torch.stack((raw[..., 0].sigmoid(), F.softplus(raw[..., 1]), raw[..., 2].sigmoid()), -1)


def outcome_losses(
    raw: Tensor, actions: Tensor, win: Tensor, floors: Tensor, hp: Tensor,
    masks: Sequence[Tensor], denominators: Sequence[float | Tensor], floors_scale: float,
) -> tuple[Tensor, Tensor, Tensor]:
    # 只监督实际执行的动作；未知结局、未结束战斗和填充行不产生监督。
    chosen = raw.gather(1, actions[:, None, None].expand(-1, 1, 3)).squeeze(1).float()
    safe = tuple(torch.where(m > 0, t, torch.zeros_like(t)) for m, t in zip(masks, (win, floors, hp)))
    errors = (
        F.binary_cross_entropy_with_logits(chosen[:, 0], safe[0], reduction="none"),
        (F.softplus(chosen[:, 1]) / floors_scale - safe[1]).square(),
        (chosen[:, 2].sigmoid() - safe[2]).square(),
    )
    return tuple((e * m).sum() / d for e, m, d in zip(errors, masks, denominators))


@torch.no_grad()
def explain_actions(
    out: Mapping[str, Tensor], labels: Sequence[str], *, in_combat: bool,
    selected_action: int | None = None, top_k: int = 5,
) -> dict:
    # 保留策略排序；预测差值不冒充策略内部的因果贡献。
    if "action_outcome_raw" not in out:
        raise ValueError("checkpoint has no action-outcome heads; train an enabled model first")
    logits, raw = out["logits"], out["action_outcome_raw"]
    if logits.ndim != 2 or logits.shape[0] != 1 or raw.shape != (*logits.shape, 3):
        raise ValueError("explain_actions expects exactly one decision")
    if not 0 < len(labels) <= logits.shape[1] or top_k < 1:
        raise ValueError("provide action labels and a positive top_k")
    if torch.isnan(logits).any() or torch.isposinf(logits).any():
        raise ValueError("nonfinite policy logits")
    legal = torch.isfinite(logits[0])
    if not legal.any() or legal[len(labels):].any():
        raise ValueError("all legal actions must have labels")
    if not torch.isfinite(raw[0, legal]).all():
        raise ValueError("nonfinite action-outcome prediction")
    probs = logits[0].softmax(-1)
    order = [i for i in torch.argsort(probs, descending=True).tolist() if bool(legal[i])]
    selected = order[0] if selected_action is None else selected_action
    if selected not in order:
        raise ValueError("selected_action must be legal")
    values = predictions(raw)[0].cpu().tolist()
    shown = order[:top_k]
    if selected not in shown:
        shown[-1] = selected
    rows = []
    for i in shown:
        rows.append({
            "action": i, "label": labels[i], "selected": i == selected,
            "policy_probability": float(probs[i]),
            "estimated_win_probability": values[i][0],
            "estimated_remaining_floors": values[i][1],
            "estimated_post_combat_hp_fraction": values[i][2] if in_combat else None,
            "difference_from_selected": {
                "win_probability": values[i][0] - values[selected][0],
                "remaining_floors": values[i][1] - values[selected][1],
                "post_combat_hp_fraction": values[i][2] - values[selected][2] if in_combat else None,
            },
        })
    return {
        "schema_version": 1, "selected_action": selected, "actions": rows,
        "semantics": "predicted outcomes after this action and continuation of the training behavior policy",
        "calibration": "not independently validated", "causal_explanation": False,
        "notice_zh": "各项为模型预测；候选动作可能缺少训练覆盖，差值不等于已验证的收益或内部决策原因。",
    }
