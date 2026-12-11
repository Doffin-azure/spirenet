# 训练监控网页

实验统一登记到 `http://127.0.0.1:8787/`。`train_multiobjective.py` 在运行目录持续原子写入 `web-progress.json`，可以用统一进度页的 `generic` 采集器读取。登记时指定远程 SSH 别名、绝对运行目录、代码提交和 `--file web-progress.json`；计数单位为“训练更新”。固定时长训练的更新总数未知，保持 `total=null`，时间预算不充当任务完成比例。

原有 `8765` 页面作为详细指标链接，展示损失、通关率及配置时限的剩余时间。训练启动配置按运行名称分别保存，多个运行不会覆盖彼此的主机和训练配置。统一页保留历史运行，完成后核验退出码和最终检查点再归档。

`py/scripts/evaluate_multiobjective.py` 对当前 SILENT A0 配置运行固定的 100 个留出种子，只启动真实游戏主机。省略 `--checkpoint` 可按训练种子重建初始网络；指定检查点则使用 EMA。两次评估必须使用相同设备与精度。评估输出各目标的 MAE、MSE、标签计数，以及通关率和 Wilson 区间；胜率 MSE 即 Brier 分数。还将初始网络用于最终策略访问的同一状态、同一动作，便于排除策略轨迹变化对预测误差比较的影响。每局完成后更新独立 `web-progress.json`，计数单位为“评估对局”。这些误差只覆盖实际执行动作，不能证明未选动作预测准确，也不是因果解释。

`py/spire/training_monitor.py` 提供只读监控服务，不启动训练。默认绑定 `127.0.0.1:8765`，页面每 5 秒更新。

未指定任务时显示等待连接，不读取本机试跑：

```powershell
./.venv/Scripts/python.exe -B py/spire/training_monitor.py
```

在本机通过已有 SSH 配置读取远程服务器日志：

```powershell
./.venv/Scripts/python.exe -B py/spire/training_monitor.py --ssh <SSH别名> --remote-script /path/to/spirenet/py/spire/training_monitor.py --run /path/to/spirenet/runs/<任务名称>
```

远程需部署同一版本的 `training_monitor.py` 和 Python 3；远端数据读取只依赖标准库。SSH 使用 BatchMode，沿用系统已有主机密钥验证，不在网页里输入或存储密钥。网页无需公开部署或开放远程端口。`--run` 单独使用时明确显示“本机日志（只读）”。

页面包含训练时间进度、预计剩余与结束时间、累计和最近 100 局训练通关率、Wilson 95% 区间、独立评估通关率、更新和样本数，以及六项预测损失的曲线与均值。读取配置、状态、指标和对局 JSON 日志；当前写入中尚未结束的 JSONL 尾行留待下次读取。缺失数据展示为未产生，不填充示例值。

超过 90 秒没有新日志时停止 ETA 推算并提示检查任务。停止、失败和已完成分别显示；停止的任务不会继续倒计时。训练进度不含环境安装和评估时间。

独立评估结果以任务目录中的 `monitor-eval.json` 接入，字段为 `win_rate`（0–1）、`wins`、`episodes`、`label`。只应在真实评估后写入该文件；未生成时保持空白。

本次验证：页面与 API HTTP 响应、JavaScript 语法检查，以及已有真实训练日志的停止状态、损失与胜率读取。未做截图或视觉测试；远程连接需指定服务器后验证。
