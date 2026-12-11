# 动作级多目标联合训练

SpireNet 可以在 PPO 训练的同时，为每个候选动作预测通关结果、剩余楼层和当前战斗结束血量。三个动作预测目标与策略共享 Transformer 及动作表示，梯度共同更新共享参数。解释接口输出结构化对比，不需要调用语言模型。

## 目标定义

| 目标 | 标签 | 损失 | 输出单位 |
|---|---|---|---|
| 通关 | 该动作所在完整对局的胜负 | BCE with logits | 预测概率，0–1 |
| 剩余楼层 | 对局终止楼层减当前楼层 | MSE，除以 `ppo.floors_scale` 计算 | 楼层数 |
| 战斗结束血量 | 当前战斗结束时队伍平均血量比例 | MSE | 0–1 |

标签使用现有 `RolloutStore` / `episode_targets` 中的真实游戏结果。只监督实际执行过的动作，其他动作依靠网络泛化。截断对局或提前释放的片段没有完整胜负与楼层标签时，沿用 `win_mask`；尚未结束的战斗没有血量标签时，沿用 `hp_mask`。非战斗决策不训练或展示战斗结束血量。被动作规则屏蔽的选择不参与动作预测损失。

训练目标为原有 PPO、状态价值和辅助损失，加上：

`0.25 × 动作通关损失 + 0.1 × 动作楼层损失 + 0.1 × 动作血量损失`

三项系数可以配置，但启用时必须全部为正。它们控制联合训练的梯度强度；策略的奖励偏好由 `[rewards]` 控制。这是共享表示的多任务联合训练。动作预测没有被硬性加权成策略分数，不能将预测差值称为原策略的因果贡献，也不能宣称得到了一条 Pareto 前沿。

## 代码位置

- `py/spire/model.py`：`ModelConfig.action_outcomes` 和 `action_outcome_head`，从候选动作表示生成三个输出。
- `py/spire/action_outcomes.py`：目标损失、单位转换、无语言模型的解释接口。
- `py/spire/learner.py`：普通 PPO 路径的联合反向传播及三项损失日志。
- `py/spire/trainstep.py`：CUDA 加速路径的相同目标，支持图捕获和微批次累积。
- `py/configs/runs/multiobjective-local.toml`：单 GPU、4 个真实游戏环境的训练配置。

## 本地运行

依照 `host/README.md`，使用自己拥有的匹配版本游戏准备程序集、生成 catalog，并编译 SpireHost。需要 .NET 9 SDK。Python 环境需要 `py/requirements.txt` 中的运行依赖。Windows 示例配置引用 `configs/real_host.toml`；Linux 需设置相应的宿主配置路径。

在 `py/` 下运行：

```powershell
python -B -m spire.train --config configs/runs/multiobjective-local.toml
```

这个配置从随机初始化开始，使用一张 CUDA 显卡、一个采样进程和四个真实宿主，默认训练静默 A0。资源设置是可调整的起点，尚未经过真实游戏吞吐和峰值内存测量。普通学习路径用于减少对本地编译工具的要求。若切换到 CUDA 加速学习器，需要按原项目要求准备原生模块。

训练期间，`metrics.jsonl` 记录 `loss_action_win`、`loss_action_floors` 和 `loss_action_hp`。它们是按微批次累加、按学习 minibatch 平均的目标损失。未出现对应标签时损失可为零，这不表示模型已经学会该目标。

同一配置的训练存档可用 `--resume` 恢复。开启新增输出会改变参数集合；现有发布权重不能直接作为这种模型的完整训练存档加载，当前没有提供旧存档迁移。关闭开关和损失系数时保留原模型参数及初始化。

## 输出解释

拿到真实局面经 tokenizer 编码的 `batch` 后，用新模型计算输出，将它交给接口：

```python
from spire.action_outcomes import explain_actions

out = model(batch)
report = explain_actions(
    out,
    action_labels,
    in_combat=in_combat,
    selected_action=chosen_action,
    top_k=5,
)
```

`batch` 必须只有一个局面，`action_labels` 的顺序与原动作行号一致。保留实际采样所需的历史和掩码。接口输出策略概率、各目标的预测、相对所选动作的预测差值，过滤非法动作；它不重排或改变策略。未传入 `selected_action` 时，展示基础策略概率最高的合法动作。策略概率按原始 logits 计算，不包含探索混合或温度调整。

输出中的概率只是一项待校准的预测。没有训练的新模型也能产生数字，不能将其用于游戏建议。正式使用前，应在未参与训练的真实对局中按决策类型统计胜负 Brier 分数、概率校准误差、楼层 MAE 和血量 MAE，并与原有状态级预测进行比较。候选动作间的差异还需要配对模拟验证；训练只观测了实际动作的后续结果，稀少动作存在覆盖不足。

这些目标的意义是“执行动作后，继续采用训练时行为策略的预期结果”，并非最优续局保证。对新的策略或游戏版本应重新评估。接口明确保留 `calibration` 和 `causal_explanation` 字段，避免将未经验证的预测包装为确切理由。

## 验证

在 `py/` 下运行：

```powershell
python -B -m unittest discover -s checks -p test_action_outcomes.py -v
```

检查目标损失的解析值、实际动作梯度、缺失标签、加权标签、微批次累积、共享表示梯度、优化器更新、真实词表下的模型存档往返、默认配置兼容、解释动作掩码，以及可用 CUDA 设备上的损失与梯度一致性、图捕获重放。测试使用张量数学输入，不模拟游戏、不报告虚构胜率。

实际游戏联合训练、模型准确率和整条异步采样流程需要游戏环境进行验证；这些检查不由上述数学和模型测试代替。
