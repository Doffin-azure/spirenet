# Linux 远程多目标训练

使用独立的工作目录和 Python 环境。需要 Python 3.11 以上、NumPy 2 以上、支持服务器驱动的 CUDA 版 PyTorch 2.7 以上，以及 .NET 9 SDK。设置 `DOTNET_ROOT`、`PATH`、`NUGET_PACKAGES` 和 `TMPDIR`，将依赖和中间文件放在有充足空间的工作盘。通过 `CUDA_VISIBLE_DEVICES` 选择空闲 GPU，配置中的 `cuda:0` 指这张可见设备。

从用户拥有的 v0.115.0 游戏安装准备 `host/game/`。游戏文件、生成的 catalog、运行日志和检查点均保持忽略状态，只通过私有连接传输。运行前核对仓库分支及提交。

```bash
bash host/make-publicized.sh
dotnet build host/SpireHost/SpireHost.csproj -c Release -nodeReuse:false -p:UseSharedCompilation=false
host/out/bin/SpireHost/release/SpireHost --export-vocab host/out/vocab-export --merge host/vocab/vocab.json
cp host/out/vocab-export/catalog.json host/vocab/catalog.json
# 将生成的 catalog 复制到可执行程序的部署输出。
dotnet build host/SpireHost/SpireHost.csproj -c Release -nodeReuse:false -p:UseSharedCompilation=false
bash host/make-dist.sh multiobjective-linux --no-build
```

使用输出中的真实 dist 路径，依次检查真实游戏、损失梯度和短训练。短训练采用独立名称，正式训练从随机权重开始。

```bash
python -B py/checks/check_real_combat_rates.py --dist host/dist/<dist> --episodes 5
cd py
python -B -m unittest discover -s checks -p test_action_outcomes.py -v
cd ..
python -B py/scripts/train_multiobjective.py --dist host/dist/<dist> --duration 180 --max-updates 3 --run-name environment-check
python -B py/scripts/train_multiobjective.py --dist host/dist/<dist> --duration 3600 --run-name multiobjective-hour
```

正式任务应在 tmux 等持续会话中运行，将标准输出和退出码保存在 `runs/`。时限从训练主进程开始计算，不包含环境安装；时限到达后完成停止和检查点保存可能多用几秒。检查 `metrics.jsonl` 的最终 stop 原因、退出码和 `ckpt/latest.pt`。当前参数为一个 actor、四个游戏环境、SILENT A0；奖励、楼层预测及三个行动指标均按现有配置保留。

统一进度页通过 SSH 读取运行目录的 `web-progress.json`，具体登记方式见 [监控说明](MONITOR.zh-CN.md)。固定时长训练登记“训练更新”，总数未知；固定种子评估登记“评估对局”，总数为 100。详细指标页可作为统一入口的附属链接。

```bash
python -B py/scripts/evaluate_multiobjective.py --config runs/multiobjective-hour/config.json --dist host/dist/<dist> --output runs/eval-initial --device cpu
python -B py/scripts/evaluate_multiobjective.py --config runs/multiobjective-hour/config.json --dist host/dist/<dist> --checkpoint runs/multiobjective-hour/ckpt/latest.pt --output runs/eval-final --device cpu
```

两次评估使用同一组预先固定且排除于训练的 100 个种子。最终评估同时比较初始模型在最终策略相同状态、相同已执行动作上的预测误差。胜率很低时，预测零胜率也能降低 Brier 分数，必须结合实际通关率判断。训练损失受策略与数据分布变化影响，不能单凭损失下降认定决策能力提高。

## 延长到累计一天

`continue_multiobjective.py` 等待首段的真实成功退出收据，核对停止原因为时限，复制第一小时检查点与配置，再通过 `--resume` 保留网络、优化器和样本计数继续训练。`--total-duration` 为累计目标秒数；续训本身的 `--duration` 会扣除已有累计时间。主训练程序的时限按每次启动计时，因此不能直接把 86400 作为已运行一小时后的续训时长。

```bash
python -B py/scripts/continue_multiobjective.py \
  --run runs/multiobjective-hour --dist host/dist/<dist> \
  --first-exit runs/multiobjective-hour.exit-code --total-duration 86400 \
  --first-eval runs/eval-hour --final-eval runs/eval-day
```

首段启动包装器仅在训练进程真正退出后将退出码写入 `--first-exit` 指定的文件。控制器应由独立 tmux 会话保持运行，标准输出保存到运行日志。重复登记会直接报错，避免重复启动续训。监控读取 `duration-plan.json` 的累计时限，统一页改为读取控制器拥有的 `web-progress-day.json`。沿用原实验号；采集文件或绑定提交改变时，使用新的运行登记 ID，将被完全覆盖的旧登记以 `--superseded` 归档，保留历史且不重复累加样本。

控制器在首段与全天结束后分别复制 `ckpt/first-hour.pt`、`ckpt/final-day.pt` 并记录 SHA256；评估只读取这些固定副本，不与持续覆盖的 `latest.pt` 争用。每个阶段用远程 CPU 完成 100 局评估，分别写独立进度文件。一小时评估和后续 GPU 训练可以同时执行。完成后核对 `continuation-exit.json`、`day-exit.json`、检查点收据和两个评估结果，再归档。异常不会自动重新启动训练。

首次启动器写 `web-progress.json`，续训启动器写 `web-progress-resume.json`，以保留首段真实终态供旧登记归档。累计控制器独立写 `web-progress-day.json`。统一页在首段终态后将旧登记标为被覆盖，再登记累计控制器，避免同时计入首段和包含首段的累计计数。
