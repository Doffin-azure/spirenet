"use strict";
const $ = id => document.getElementById(id);
const pct = value => value == null ? "—" : `${(value * 100).toFixed(1)}%`;
const num = value => value == null ? "—" : Number(value).toLocaleString("zh-CN");
const loss = value => value == null ? "—" : Number(value).toFixed(5);
const duration = seconds => `${Math.floor(seconds / 60).toString().padStart(2,"0")}:${Math.floor(seconds % 60).toString().padStart(2,"0")}`;
let current = null;
const victoryPanel=document.createElement("section");
victoryPanel.className="panel";
victoryPanel.innerHTML='<h2>通关卡组与遗物</h2><p class="muted">仅展示真实终局的永久牌组；升级等级与张数分别列出。训练、正式评估、路线诊断分别标注。旧对局未保存的数据无法补录。</p><p id="victory-count" class="muted"></p><div id="victory-list"></div>';
document.querySelector("footer").before(victoryPanel);
let victorySignature="";
function victories(data){
  const rows=data.victories || [], signature=JSON.stringify(rows);
  if(signature===victorySignature)return;
  victorySignature=signature;
  const recorded=rows.filter(r=>r.victory_inventory?.status==="complete").length;
  text("victory-count",`${rows.length} 局通关记录 · ${recorded} 局有完整卡组`);
  $("victory-list").replaceChildren();
  for(const row of [...rows].reverse()){
    const detail=document.createElement("details"), summary=document.createElement("summary");
    const source={training:"训练",evaluation:"正式评估",route_probe:"路线诊断",recording_check:"记录验证（独立重跑）"}[row.source] || row.source;
    summary.textContent=`${source} · ${row.seed} · 第 ${row.floor} 层 · 模型 ${row.version_last ?? row.version ?? "未知"}`;
    detail.appendChild(summary);
    const inventory=row.victory_inventory;
    if(!inventory || inventory.status!=="complete"){
      const p=document.createElement("p");p.textContent=inventory ? "终局数据不完整，无法展示准确卡组。" : "此局未记录卡组与遗物。";detail.appendChild(p);
    }
    if(inventory?.status==="complete")for(const player of inventory.players){
      const title=document.createElement("p");title.textContent=`${player.character} · 座位 ${player.seat+1} · ${player.deck_count} 张牌`;detail.appendChild(title);
      const table=document.createElement("table"), head=document.createElement("tr");
      for(const label of ["卡牌 ID","升级等级","张数","附魔 ID / 数量"]){const th=document.createElement("th");th.textContent=label;head.appendChild(th);}table.appendChild(head);
      for(const card of player.cards){const tr=document.createElement("tr");for(const value of [card.name,card.upgrade,card.count,card.enchant_id ? `${card.enchant_id} / ${card.enchant_amount}` : "—"]){const td=document.createElement("td");td.textContent=value;tr.appendChild(td);}table.appendChild(tr);}
      const wrap=document.createElement("div");wrap.className="table-wrap";wrap.appendChild(table);detail.appendChild(wrap);
      const relics=document.createElement("p");relics.textContent=`遗物（${player.relics.length}）：`+player.relics.map(r=>r.name).join("、");detail.appendChild(relics);
    }
    $("victory-list").appendChild(detail);
  }
}
const routePanel=document.createElement("section");
routePanel.className="panel";
routePanel.innerHTML='<h2>路线选择诊断</h2><p class="muted" id="route-source"></p><p class="muted">独立 CPU 对局每小时采样最新检查点，使用训练时的随机策略。问号指地图图标，实际进入后可能触发战斗。仅统计需要模型选择的节点；自动经过的节点不计入。</p><div class="table-wrap"><table><thead><tr><th>范围</th><th>地图选择数</th><th>问号 / 全部</th><th>有其他类型可选时选问号</th><th>均匀选节点参考</th><th>可选战斗时选问号</th><th>普通战斗 / 精英 / 其他</th></tr></thead><tbody id="route-rows"></tbody></table></div><p class="muted">比例高于均匀参考表示偏好问号，不直接代表策略不合理；各幕样本受存活率影响。统计为当前诊断批次，刷新批次后不与旧模型混合。</p>';
document.querySelector("footer").before(routePanel);
function routes(data){
  const r=data.routes;
  text("route-source",r ? `${r.source} · 模型 ${r.version} · ${r.policy} · ${r.episodes}/${r.expected_episodes} 局 · ${{finished:"本批完成",failed:"诊断失败，保留已采集数据",running:"采样中"}[r.state] || r.state} · 更新 ${new Date(r.updated*1000).toLocaleString("zh-CN")}` : "等待路线诊断数据；训练历史没有候选路线记录，无法补算。");
  $("route-rows").replaceChildren();
  for(const g of r?.groups || []){
    const tr=document.createElement("tr"), s=g.selected;
    const ratio=(n,d)=>d ? `${pct(n/d)} (${n}/${d})` : "暂无样本";
    [g.act == null ? "全部" : `第 ${g.act+1} 幕`,num(g.count),ratio(s.Unknown || 0,g.count),ratio(g.mixed_unknown,g.mixed_count),g.mixed_count ? pct(g.uniform_expected/g.mixed_count) : "暂无样本",ratio(g.combat_unknown,g.combat_count),`${s.Monster || 0} / ${s.Elite || 0} / ${g.count-(s.Unknown || 0)-(s.Monster || 0)-(s.Elite || 0)}`].forEach(v=>{const td=document.createElement("td");td.textContent=v;tr.appendChild(td);});
    $("route-rows").appendChild(tr);
  }
}
function text(id,value){$(id).textContent=value;}
function chart(){
  const key=$("metric").value;
  const points=(current?.history || []).filter(p=>Number.isFinite(p[key]) && Number.isFinite(p.elapsed));
  $("chart").replaceChildren();
  $("chart").style.display=points.length ? "block" : "none";
  $("chart-empty").style.display=points.length ? "none" : "block";
  if(!points.length){text("chart-range","—");return;}
  const low=Math.min(...points.map(p=>p[key])), high=Math.max(...points.map(p=>p[key]));
  const x0=points[0].elapsed, x1=points[points.length-1].elapsed;
  const positions=points.map(p=>`${20+860*(p.elapsed-x0)/Math.max(1,x1-x0)},${160-140*(p[key]-low)/Math.max(1e-9,high-low)}`).join(" ");
  const line=document.createElementNS("http://www.w3.org/2000/svg","polyline");
  line.setAttribute("points",positions);line.setAttribute("fill","none");line.setAttribute("stroke","#86e3c4");line.setAttribute("stroke-width","2.5");$("chart").appendChild(line);
  text("chart-range",`${duration(x0)} – ${duration(x1)} · 损失 ${loss(low)} – ${loss(high)}`);
}
function render(data){
  current=data;
  routes(data);
  victories(data);
  const labels={pending:"等待启动",running:"训练中",completed:"训练时段完成",stopped:"已停止",failed:"异常退出",stale:"日志未更新"};
  text("status",labels[data.status] || data.status);$("status").dataset.status=data.status;
  text("source",data.source);text("percent",pct(data.progress));$("progress").value=data.progress;
  text("remaining",data.remaining == null ? "—" : duration(data.remaining));
  text("elapsed",`${duration(data.elapsed)} / ${duration(data.duration)}`);
  text("eta",data.eta ? `预计结束 ${new Date(data.eta*1000).toLocaleTimeString("zh-CN")}` : "任务运行且日志正常时显示预计结束时间");
  text("run",data.run || "远程任务尚未连接");text("message",data.message);
  text("win",pct(data.win_rate));text("wins",`${num(data.wins)} 次通关 / ${num(data.episodes)} 局（不含主动停止的局）`);
  text("interval",data.win_interval ? `95% 置信区间 ${pct(data.win_interval[0])} – ${pct(data.win_interval[1])}` : "95% 置信区间 —");
  text("recent",pct(data.recent_win_rate));text("recent-count",`最近 ${num(data.recent_count || 0)} 局`);
  text("eval",pct(data.eval?.win_rate));text("eval-count",data.eval ? `${num(data.eval.wins)} / ${num(data.eval.episodes)} 局 · ${data.eval.label || "独立评估"}` : "尚未产生评估结果");
  text("updates",`${num(data.updates)} 次更新`);text("samples",`${num(data.samples)} 个训练样本`);
  $("losses").replaceChildren();
  for(const row of data.losses || []){
    const tr=document.createElement("tr");
    const change=row.first_mean > 0 ? row.recent_mean/row.first_mean-1 : null;
    [row.label,loss(row.latest),loss(row.first_mean),loss(row.recent_mean),change == null ? "—" : `${change>0?"+":""}${pct(change)}`].forEach((value,i)=>{
      const td=document.createElement("td");td.textContent=value;if(i===4 && change != null)td.className=change<=0?"down":"up";tr.appendChild(td);
    });$("losses").appendChild(tr);
  }
  text("health",data.errors ? `宿主崩溃 ${data.errors.crashes} · 超时 ${data.errors.timeouts} · 异常中断 ${data.errors.aborted} · 丢失 ${data.errors.lost}` : "等待远程任务健康信息");
  text("updated",data.last_update ? `日志更新 ${new Date(data.last_update*1000).toLocaleTimeString("zh-CN")} · 每 5 秒刷新` : "每 5 秒自动刷新");chart();
}
let busy=false;
async function refresh(){
  if(busy)return;busy=true;$("refresh").disabled=true;
  try{const response=await fetch("/api/status",{cache:"no-store",signal:AbortSignal.timeout(20000)});if(!response.ok)throw new Error("unavailable");render(await response.json());}
  catch{ text("status","连接中断");$("status").dataset.status="offline";text("message","无法读取训练日志。页面保留最后一次数据，请检查服务器连接。");text("remaining","—");text("eta","连接恢复后重新计算预计时间");}
  finally{busy=false;$("refresh").disabled=false;}
}
$("refresh").addEventListener("click",refresh);$("metric").addEventListener("change",chart);refresh();setInterval(refresh,5000);
