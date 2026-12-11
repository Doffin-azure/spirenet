from __future__ import annotations

import math
from typing import Mapping, Sequence

import torch
import torch.nn.functional as F
from torch import Tensor


OBJECTIVES = ("damage_per_turn", "block_per_turn", "draw_per_turn")


def validate_coefficients(coef: Sequence[float]) -> None:
    if len(coef) != 3 or not all(math.isfinite(c) and c >= 0 for c in coef):
        raise ValueError("action_outcome_coef requires three finite nonnegative coefficients")
    if any(coef) and not all(c > 0 for c in coef):
        raise ValueError("enable all three action objectives together, or disable all three")


def predictions(raw: Tensor) -> Tensor:
    return F.softplus(raw)


def outcome_losses(
    raw: Tensor, actions: Tensor, damage: Tensor, block: Tensor, draw: Tensor,
    masks: Sequence[Tensor], denominators: Sequence[float | Tensor], scales: Sequence[float] = (30., 20., 5.),
) -> tuple[Tensor, Tensor, Tensor]:
    # 只监督实际执行的动作；未知结局、未结束战斗和填充行不产生监督。
    chosen = raw.gather(1, actions[:, None, None].expand(-1, 1, 3)).squeeze(1).float()
    safe = tuple(torch.where(m > 0, t, torch.zeros_like(t)) for m, t in zip(masks, (damage, block, draw)))
    errors = tuple(((F.softplus(chosen[:, j]) - safe[j]) / scales[j]).square() for j in range(3))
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
            "predicted_combat_rates": {key: values[i][j] if in_combat else None for j, key in enumerate(OBJECTIVES)},
            "difference_from_selected": {key: values[i][j] - values[selected][j] if in_combat else None
                                         for j, key in enumerate(OBJECTIVES)},
        })
    return {
        "schema_version": 2, "selected_action": selected, "actions": rows,
        "semantics": "remaining combat totals per remaining round, including current round; team totals",
        "calibration": "not independently validated", "causal_explanation": False,
        "notice_zh": "各项为模型预测；候选动作可能缺少训练覆盖，差值不等于已验证的收益或内部决策原因。",
    }
