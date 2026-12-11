# 战斗指标联合训练

PPO 与三个动作级预测目标共同更新共享 Transformer。解释接口直接输出候选动作的预测指标和差值，不依赖语言模型。

| 指标 | 真实标签 |
|---|---|
| 每回合伤害 | 从当前动作执行前到本场战斗结束，敌人实际损失的血量总和 / 剩余回合数 |
| 每回合格挡 | 同一期间玩家获得的格挡总量 / 剩余回合数 |
| 每回合抽牌 | 同一期间玩家实际抽牌次数 / 剩余回合数 |

剩余回合数包含当前回合，当前回合只计决策之后的增量。伤害不含敌人格挡吸收与过量伤害；格挡统计获得量，不代表有效抵挡量；抽牌包含后续自然抽牌，生成卡牌不算抽牌。多人模式为团队总量。战斗外动作和未完成的战斗不提供这些标签。

`CombatOutcomes` 只读订阅游戏 `CombatHistory.Changed`，逐条累计记录，覆盖自动行动、跨回合以及最后击杀。统计在每局初始化时归零，在战斗结束后保留。协议 GLOBAL 的 23、62、63 分别携带累计伤害、格挡和抽牌数；HEADER[15] 的高字节为统计协议版本 1，低 24 位为当前或刚结束战斗的回合数。这些槽位没有进入 tokenizer 的策略特征。

`episode_targets` 用战斗末尾累计值减去当前值，再除以剩余回合数。缺失统计协议、截断、未完成战斗不提供监督。标签通过 Segment、IPC、RolloutBatch 传入普通和 CUDA 学习路径；只监督实际执行的合法动作。

三个输出均为 softplus 非负实数，单位直接对应伤害点、格挡点、张。MSE 分别用 30、20、5 缩放，权重由 `ppo.action_outcome_coef` 控制，当前为 `[0.25, 0.1, 0.1]`。损失按 minibatch 总样本权重归一化，填充、缺失标签和被屏蔽动作不贡献梯度。日志为 `loss_action_damage`、`loss_action_block`、`loss_action_draw`。

当前配置保留楼层推进奖励（每推进一层 +0.01）和状态级剩余楼层预测损失（`ppo.aux_floors=0.1`，标签按 `floors_scale=50` 缩放），同时保留通关、死亡、精英、Boss 奖励以及原有状态级通关与战后血量预测。三个动作级战斗指标共同训练。多目标预测帮助学习共享表示；策略仍由 PPO 优化。预测差值不能被解释成策略内部的因果贡献，也没有独立验证的准确率或校准保证。

## 本机环境与启动

宿主固定为游戏 v0.115.0，commit `5b7e59a8`，程序集 SHA256 为 `395dc11003ea6abed934d9ce13cec62c151715b30399a0d7805978a4e3bdbbf0`。需自行拥有游戏；程序集、生成的 catalog、训练检查点均不入 Git。

使用 .NET SDK 9.0.321、Python 3.13、PyTorch 2.11.0+cu128。仓库 `.venv` 复用本机已有的 CUDA PyTorch，pytest 安装在虚拟环境中。完整 Python 依赖见 `py/requirements.txt`。

从仓库根目录准备宿主：

```powershell
python -B host/tools/prepare_game_dir.py "你的 v0.115.0 游戏目录"
./host/make-publicized.ps1
dotnet build host/SpireHost/SpireHost.csproj -c Release -nodeReuse:false -p:UseSharedCompilation=false
./host/out/bin/SpireHost/release/SpireHost.exe --export-vocab host/out/vocab-export --merge host/vocab/vocab.json
Copy-Item host/out/vocab-export/catalog.json host/vocab/catalog.json
./host/make-dist.ps1 -Label combat-rates-v0115
```

词表版本 5，vocab hash `0xD47C2735`，catalog hash `0x19EDFBF9`。训练使用不可变 dist 目录。将下面的路径替换为构建命令实际打印的 dist 目录：

```powershell
./.venv/Scripts/python.exe -B py/scripts/train_multiobjective.py --dist host/dist/<stamp>-combat-rates-v0115 --duration 3600
```

默认从随机权重开始，单 GPU、4 个真实环境，静默 A0。默认启动器运行 300 秒；用 `--duration` 指定训练时长，`--max-updates` 限制更新数，`--resume` 恢复同一运行。训练文件位于 `runs/<run-name>/`；启动器只在被忽略的 runs 目录生成本机配置。旧版模型和旧指标检查点不适用于这组目标。

## 解释接口

```python
from spire.action_outcomes import explain_actions

report = explain_actions(model(batch), action_labels, in_combat=True,
                         selected_action=chosen_action, top_k=5)
```

输入 batch 仅包含一个真实决策，动作标签必须与动作行一致。返回策略概率、三个战斗指标、相对选中动作的差值；战斗外指标为 null。概率为原始策略 softmax，未包含采样温度或探索混合。候选动作按策略概率排序，不用预测指标重新排序。

## 验证范围

7 项数学、梯度、模型存档和 CUDA 图捕获检查通过。v0.115.0 宿主编译、启动、词表导出、补丁清单和部署校验通过；5 局真实随机合法动作对局得到 271 个战斗标签。短训练及检查点恢复累计完成 3 次 PPO 更新、6,269 个样本、112 个完整对局，宿主无崩溃、超时或异常中断。三个目标损失均有有限非零记录。这些结果验证运行链路，不证明模型的对局能力和指标预测准确率。

```powershell
# 在 py 目录运行
../.venv/Scripts/python.exe -B -m unittest discover -s checks -p test_action_outcomes.py -v
# 在仓库根目录运行真实对局检查
./.venv/Scripts/python.exe -B py/checks/check_real_combat_rates.py --dist host/dist/<stamp>-combat-rates-v0115
```

正式评估应使用未参与训练的对局，报告三个指标的 MAE，并按决策类型和动作覆盖情况分组。当前验证覆盖静默 A0；其他角色、新版规则的所有边界情况及完整上游回放验证尚未覆盖。
