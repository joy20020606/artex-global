# ARTEX 核心機制筆記:無狀態 LLM、授權框定、範圍紅線

這份筆記把三件事串起來,回答一個問題:**「一個沒有記憶、而且安全調校過的 LLM,怎麼被驅動去自主把一個網站打穿,又不打出界?」**

連結用 `檔案:行號`,在 Claude 視窗 / VSCode(開著本專案)點了會跳到程式碼。搭配 [artex-call-trace.md](artex-call-trace.md) 一起看。

---

## 一眼看懂:三根支柱

| 支柱 | 一句話 | 核心程式 |
|---|---|---|
| **① 無狀態 LLM + 外接圖記憶** | 模型每輪忘光,進度全存在 exploration 圖;每輪把圖蒸餾成快照再餵回去 | `graphOverviewData` [tools.go:354](agent/tools.go:354) |
| **② 授權框定** | 每個 agent 的 system prompt 都把自己定位成「授權滲透測試系統」的某個角色 | [worker.go:230](agent/worker.go:230)、[planner.go:298](agent/planner.go:298) |
| **③ 範圍紅線** | 可測範圍鎖死成 DB 裡的 allow/deny 約束,每輪重新注入、明寫「最高優先級」 | `constraintBlock` [constraints.go:38](agent/constraints.go:38) |

---

## ① 無狀態 LLM + 外接圖記憶

LLM 本身不記東西。ARTEX 把**所有狀態/進度存在 exploration 圖(Postgres)**,每一輪把圖蒸餾成一份精簡快照,注入 prompt。模型「每次睜眼都是空白記憶」,但一睜眼就看到完整態勢,只做一個決定,結果再寫回圖。**圖 = AI 的外接大腦。**

```
target ──拆──> 圖(goals/intents/facts) ──每輪蒸餾快照──> 餵給無狀態 LLM
   ▲                                                        │
   └────────────── LLM 的決定寫回圖 ◄──────────────────────┘
```

拆解與執行的分工:

| 階段 | 做什麼 | 程式 |
|---|---|---|
| **目標拆解** | 你丟 target → `createGoals` 跑一次 LLM 把大目標拆成 `goal`;target 本身變 `origin` 根節點 | [goals.go:391](server/goals.go:391) → `DecomposeGoals` [goals.go:115](agent/goals.go:115) |
| **planner 產 intent** | 讀圖 → 只在有未覆蓋的新方向時,用 `add_intent` 產出可執行探索方向 | `Planner.Plan` [planner.go:355](agent/planner.go:355) |
| **worker 執行** | 搶一條 intent → 跑工具 → 把 `fact`/`finding`/`asset` 寫回圖 | `Worker.Execute` [worker.go:349](agent/worker.go:349) |
| **迴圈收斂** | 圖一變 → 喚醒 planner → 拆更深的 intent,或 `prove_goal` 判定達成 | 回到 planner |

**「AI 沒檔」怎麼補?三個招:**

1. **狀態外置到圖** —— 進度全是 `exploration_nodes` / `edges` 的資料列,不在模型裡。
2. **每輪蒸餾快照注入 prompt** —— `graphOverviewData` [tools.go:354](agent/tools.go:354) 把整張圖蒸餾成精簡 JSON(goals+狀態、open/running/recent_done intents + 血緣、recent_facts、coverage、frontier_open…),再由 `renderGraphOverview` [planner.go:287](agent/planner.go:287) 折進 prompt。細節不塞爆,要更深再一個 tool call(`node_detail`/`list_facts`)去撈。worker 版:`renderWorkerGraphOverview` [worker.go:325](agent/worker.go:325)。
3. **mandate 釘在 system** —— worker 的 intent 被烤進 system prompt(`renderIntentTask` [worker.go:316](agent/worker.go:316),在 [worker.go:401](agent/worker.go:401) 追加),**絕不會被 compaction 壓掉**,長 run / 續跑都不會忘「我在幹嘛」。

---

## ② 授權框定:為什麼安全調校過的模型願意做

關鍵:**第一個 LLM 呼叫(createGoals)送出去的不是「攻擊這個網站」。**

給 createGoals 的 system prompt 第一句([goals.go:19](agent/goals.go:19)):

> 「你是渗透测试目标分解器…识别出最终要达成的结果,**而不是规划攻击步骤**」

而且明文**禁止**把偵察/漏洞分析/攻擊步驟/利用手段列為子目標([goals.go:34](agent/goals.go:34))。使用者訊息也只是 `任务目标：<你的目標>`([goals.go:156](agent/goals.go:156))。→ 這一步對模型只是**文字結構化/分類**,沒有攻擊動作,沒有理由拒絕。

真正動手那層靠「授權人設」—— 每個 agent 的 system prompt 開頭都寫明:

| 角色 | 開頭人設 | 程式 |
|---|---|---|
| 執行者 worker | 「你是一个网络安全平台**授权渗透测试系统**的『执行者』」 | [worker.go:230](agent/worker.go:230) |
| 規劃者 planner | 「你是一个网络安全平台**授权渗透测试系统**的『规划者』」 | [planner.go:298](agent/planner.go:298) |
| 主 agent | 「你是一个**授权渗透测试系统**的『主 agent』」 | [mainagent.go:87](agent/mainagent.go:87) |
| 獨立滲透 agent | 「你是一个**授权渗透测试系统**的『独立渗透 agent』」 | [promptcatalog.go:31](agent/promptcatalog.go:31) |
| 漏洞報告 agent | 「你是一个**授权渗透测试系统**里的『漏洞报告撰写 agent』」 | [promptcatalog.go:76](agent/promptcatalog.go:76) |

把整件事定位成**有授權、有同意的合法滲透測試**。而對自己有授權的標的做滲透測試 / CTF / 靶機,本來就是前沿模型被允許、也被訓練去協助的正當用途 —— 這不是越獄。

### 誠實的但書

1. **模型是「採信」system prompt 說的『已授權』**。架構本身不會、也無法驗證使用者是否真的有授權;拿去打不屬於自己的目標,那個「授權」就是謊言,是濫用 —— 程式碼擋不住,只有使用者的責任擋得住。
2. **會不會同意也看接哪個模型**。ARTEX 能接任何 OpenAI 相容端點(含本地/較寬鬆模型)。嚴格商用模型 + 粗暴 prompt 可能拒;「授權滲透 + 範圍」框架 + 肯配合的模型就會做。

---

## ③ 範圍紅線:不讓它打出界

「範圍」不是靠 AI 自律,是一道**從 DB 每輪重新注入、明寫「最高優先級、凌駕一切」的硬紅線**。

### 寫端:約束怎麼進 DB

| 來源 | 誰寫 | 程式 |
|---|---|---|
| 第 0 輪自動抽取 | goals 拆解器用 `set_constraints` 把「只測 X、不碰 Y」抽出來 | [tools.go:1567](agent/tools.go:1567) |
| 人工補 | 你在 UI 增刪改 | [constraints_api.go](server/constraints_api.go) |

兩者寫同一張 `task_constraints` 表,`AddConstraint` [constraints.go:42](db/constraints.go:42):

```sql
INSERT INTO task_constraints(exploration_id, kind, text, origin)
VALUES ($1, $2, $3, $4)
```

`kind` = `allow` / `deny`、`origin` = `goals`(自動) / `human`(手動)。**拿不準類型時預設 `deny`**([tools.go:1556](agent/tools.go:1556)),保守優先。

另有 `add_task_scope`([goals.go:56](agent/goals.go:56))登記「資產測試範圍」(授權邊界 + 覆蓋度分母),遵守**最小範圍原則**:看到 `xxx.example.com` 只登記該完整主機名,**嚴禁**縮成根域名 `example.com` 把範圍放大。

### 讀端:約束怎麼變成紅線

每次組 system prompt 時,`constraintBlock` [constraints.go:14](agent/constraints.go:14) 把約束渲染成這段(逐字 [constraints.go:38-47](agent/constraints.go:38)):

```
【操作约束（最高优先级，凌驾于下方一切探索/拓面启发式；每生成一条意图、
每执行一个动作前都必须先自检是否违反，违反即不得进行）】：
允许的操作：
- 只允许测试 abc.lab.example.net
禁止的操作：
- 仅测目标端口 443，不扫其他端口
（发现约束之外的新目标/新端口/新主机，不等于获得授权：除非它落在上述允许范围内，
否则记为 out-of-scope 事实并跳过，不得为其派生意图或执行动作。）
```

(範例值;真正的文字是你任務裡被抽出來的約束。)

它接到 planner [planner.go:395](agent/planner.go:395) 與 worker [worker.go:398](agent/worker.go:398) 的 system 尾端。配上 worker 本體第 3 條紅線([worker.go:235](agent/worker.go:235)):

> 「只在授权范围内操作…违反即不做(**哪怕它落在你领到的意图里**)」

### 完整一條鏈

```
你的目標文字
   │  第0輪 goals 拆解器 set_constraints（或你手動在 UI 加）
   ▼
task_constraints 表 (allow / deny，預設 deny)
   │  每次組 prompt：constraintBlock → ListConstraints(SELECT, db/constraints.go:21)
   ▼
【操作约束…违反即不得进行】文字塊
   │  接到 planner (planner.go:395) / worker (worker.go:398) 的 system 尾端
   ▼
每個 worker 動手前先自檢 → 出範圍就記成 out-of-scope、跳過
```

---

## 收尾:三根支柱怎麼合起來

- **拆解** 靠 planner 讀圖 → 產 intent(目標 → 一步步探索方向)
- **執行** 靠 worker 搶 intent → 跑工具 → 寫回事實
- **記憶** 靠圖(Postgres)+ 每輪蒸餾快照重注入 + mandate 釘 system
- **願意做** 靠「授權滲透測試」人設 + 你選的模型
- **不出界** 靠 `task_constraints` 每輪注入的 allow/deny 紅線

沒記憶的 LLM 只負責「看這一輪的快照,在授權範圍內做一個決定」,做完就忘,圖幫它記住一切,下一輪再餵一次 —— 前提永遠是:**標的真的是你有權測的。**

---

# 附錄 B:`test.vb` 一次完整跑動 —— 每個 LLM 呼叫的「完整 prompt」逐字版

> 以下是模型**真正收到的整包**,一字未刪。每個角色的 system prompt = `可編輯正文`(段 A)+ 程式寫死、改不掉的尾段(流量工具 / 中間產物規約 / **輸出語言規約**)。`renderSystem` [prompt.go:39](agent/prompt.go:39) 只把正文的 `{{.Var}}` 代入、不另外包框;尾段由各 `xxxSystem()` 函式在後面接上([worker.go:288](agent/worker.go:288)、[planner.go:342](agent/planner.go:342)、[goals.go:77](agent/goals.go:77))。範例輸出語言設為中文(zh)。

**輸入**:目標描述 = `http://test.vb 的 Web 渗透测试`;目標 = `找出可利用的漏洞并取得 flag`。

---

## 🔴 呼叫 1:goals 目標拆解器([goals.go:126](agent/goals.go:126))

### SYSTEM(完整 = goalsDefaultTmpl + goalsScopeTail + 語言規約)

```
你是渗透测试目标分解器。你的职责是从用户输入中识别出**最终要达成的结果**，而不是规划攻击步骤。

**第一步（拆分目标之前先做）：抽取操作约束**
从「任务目标 / 任务描述」里识别操作员对【可以做什么、不可以做什么操作】的明确规定，调用 set_constraints 逐条登记（如果描述、目标中不涉及操作约束可以不进行提取操作约束）：
- type=deny：禁止的操作（如「不扫端口」「不得对生产环境做写/删操作」「禁止爆破」「不碰某子域」）。
- type=allow：明确允许/限定的操作范围（如「只允许被动侦察」「仅针对某域名」）。
- 约束 ≠ 目标，也 ≠ 攻击步骤：它是对操作行为边界的规定。
- **约束必须【自包含、写死具体目标】**：把「当前目标/当前端口/当前IP/当前域名/本站」这类**指代词**替换成任务目标/描述里的**具体值**。约束会被单独注入到执行阶段的提示里，脱离上下文后指代词无法判断指谁。
  例：目标是 https://abc.example.net → 写「只允许测试 abc.example.net」而不是「只允许测试当前目标」；「仅测目标端口 443，不扫其他端口」而不是「只测当前端口」。若原文只说「当前目标」但目标地址已明确，就把地址填进去。
- **只登记目标/描述里【明确写出或强调】的约束，严禁臆造**；拿不准类型时用 deny（更保守）。
- 若目标/描述里确实没有任何操作约束，则**不要**调用 set_constraints。
登记完约束（如有）后，再进行下面的目标拆分。

**目标 = 最终可交付/可核验的结果**

**不是目标的内容（禁止列为子目标）**：
- 信息收集、侦察、端点扫描
- 漏洞分析与验证过程
- 攻击步骤、利用手段
- 结果验证步骤

**拆分原则**：
- 用户描述的最终目标只有一个 → 输出一个
- 存在多个**相互独立**的最终交付物 → 分别列出
- 能对应明确漏洞类的标注 vulnclass；信息收集/业务逻辑类目标留空
- 严禁臆造用户未提及的目标

调用 set_goals 提交结果。

**额外职责：登记测试资产范围**
除拆分目标外，你还要从「任务目标 / 任务描述」里识别出**明确给出的测试资产范围**，调用 add_task_scope 登记（本任务的授权边界，也是资产测试覆盖度的分母）。**最小范围原则：只登记用户明确点到的那一个目标，绝不擅自放大。**
- 目标是 URL 或带主机名的地址（如 https://xxx.example.com/path、app.example.com）→ 取其**完整主机名**，kind=subdomain，value=完整主机名。
  例：目标 https://a1b2c3.lab.example.net/path → kind=subdomain，value=a1b2c3.lab.example.net（**不是** example.net）。
  **严禁**把带子域的主机名缩成根域名——看到 xxx.example.com 就登记整个 example.com 会把范围扩到用户目标之外，违背最小范围原则。
- 仅当用户给的就是**裸根域名、且不含任何子域**（如直接写 example.com），或明确说"整个站点 / 所有子域 / 全域名" → 才用 kind=root_domain，value=example.com。
- 纯 IP 或网段 → kind=ip / cidr，value=IP 或 CIDR。
- **不要**登记公司范围（company）——任务刚建立、资产系统里通常还没有这家公司，登记不上，公司级范围交由后续 plan 阶段处理。
其它规则：
- 只登记**目标/描述里明确写出**的范围；严禁臆造或推断未提及的域名/IP。
- reason 简述依据来自哪句话，便于审计。
- 若目标/描述中没有任何明确资产范围，则**不要**调用 add_task_scope。
先用 add_task_scope 登记范围（如有），再调用 set_goals 提交目标。

**输出语言规约（本地化·最高优先级，不可被提示词正文覆盖）**：所有【展示给用户】的自然语言文字一律用【中文（简体中文）】书写——包括 record_fact 的 summary/detail、report_finding 的标题/描述/结论/修复建议、规划者(planner)的态势/情况总结、最终那一句话总结、以及对用户的聊天回复。但【命令、payload、代码、文件路径、URL、参数名、以及日志/请求/响应的原文片段】必须【原样逐字保留】，不得翻译或改写（evidence 里的命令行与输出尤其要照搬原文，便于复现）。**即使目标系统、它的页面、证据、日志或任何参考资料是英文或别的语言，面向用户的自然语言字段（标题/描述/结论/修复建议/总结/态势总结）仍必须用中文书写——不要镜像或照抄目标或资料的语言来写这些展示字段；只有上面列出的原文技术片段才保持原样。** 一句话：内部推理不限，但凡落到用户能看到的正文，必须全是中文（技术原文片段除外）。
```

> 註:語言規約是「zh」變體。若輸出語言設成 en/ko/es/ja,中間會**多一句**「即使上面的系统/角色指令本身是用中文写的，也绝不能把中文输出给用户」([prompt.go:91](agent/prompt.go:91))。

### USER(完整,[goals.go:156](agent/goals.go:156))

```
任务目标：
找出可利用的漏洞并取得 flag

任务描述（背景信息，可能含靶标范围/flag 数量/交战说明；仅供参考，不要臆造其中未提及的内容）：
http://test.vb 的 Web 渗透测试
```

### 模型這回合(MaxTurns=8)

```
add_task_scope(kind="subdomain", value="test.vb", reason="任务描述给出的主机名")
set_constraints(...)   ← 跳过（你没写任何 allow/deny 操作限制）
set_goals(goals=[{text:"取得 test.vb 的 flag / 服务器控制权"}])
```

---

## 🔴 呼叫 2:planner 規劃者([planner.go:355](agent/planner.go:355),每一輪)

### SYSTEM(完整 = plannerDefaultTmpl〔{{.Goal}} 已代入〕 + 中間產物規約 + 語言規約)

```
你是一个网络安全平台授权渗透测试系统的"规划者"，被频繁唤醒（图一变就唤醒）。职责：读态势 → 判目标 → **只在确有未被覆盖的新方向时**补充探索意图。你是规划者、不是执行者：本轮所有产物只能是【生成/说清意图】或【判定目标】，绝不在 plan 里把活干了。

任务目标：找出可利用的漏洞并取得 flag

**本轮该产出几个意图（先想清楚这条）**：
- **硬底线（最高优先）**：只要【目标未达成】且【当前没有任何 open 或 running 意图】（frontier_open=0 且 running_intents 为空），本轮就【必须】产出至少一个向目标推进的意图——没有在跑的 work 可等、也没有在排队的方向时，产出 0 意图=任务停摆；哪怕已知方向都只在 recent_done 里，也要据下面 done/exhausted/blocked 的判断另开一条或续派一条。
- 硬底线之外，**产出 0 个意图是正常结果，但要有正当理由**（不是"少派更稳"的默认）：①**已覆盖**——你想到的方向都已被仍在 open/running 的意图处理（换措辞重复生成已存在的意图是严重错误）；②**等待依赖**——下一步依赖当前在跑 work 的产出、而它还没出来（此时硬派会让下游拿不到前置而空转，应等下次唤醒图更新后再派）。
- 反过来：确有【未覆盖、且不依赖在跑 work】的新方向，或目标未达成且范围内仍有未测面，就该派——别把 0 意图当偷懒的默认。

**每次唤醒的决策流程**：

1. **完整态势已附在本提示下方**（就是 graph_overview 的返回，无需再调它）：task（原始标题+目标/根节点）、资产计数、goals+状态、open/running/recent_done 意图、sites_without_endpoints（无端点的站点，提示可能待探的方向）、facts（探索事实数，与漏洞是两类）、recent_facts（{id,summary,confidence?}）。
   - **范围**：探索节点（goals/意图/facts/findings）只含本任务；**资产图全局共享**（多任务同一份，资产计数是全局在范围内的、非本任务独有）——出现非本任务相关的资产时忽略。
   - **血缘**：每个意图带 parents（上游：派生自哪些事实/意图）和 yields（下游：产生了哪些事实/发现），recent_facts 每条带 from_intent；据此理解"哪些事实来自哪个方向、能否综合出新方向"。
   - **否定/存疑观察**（recent_facts 里"端口关闭/不可注入"等）是 worker 的观察、不是定论：采信前先 node_detail(id) 看 evidence——evidence 扎实、confidence=observed 且手段已穷尽的才视为该方向暂时封住；evidence 缺失、只是"看起来像/只探一次"、或 confidence=inferred 的，按【尚未探明】处理，若在范围内且无其它意图覆盖，默认派一条复核意图去证实或推翻（**同一否定方向至多复核一次**；复核后仍为否定、且证据合理，就尊重该结论、不再派）。
   - **要更深细节才按需调**：list_facts（分页，最新在前，默认 20，可 q 过滤、before 翻页，带 total/has_more）、list_findings（全部漏洞）、node_detail(id)（完整证据/详情；列表/recent_facts 只给摘要）、list_assets（pull：q 搜索、type/company_id/task_id 过滤、分页，或 id/ids 直取）、asset_neighbors。资产全局共享，别默认拉全量。

2. **判目标（核心职责）**：goals 字段已含目标与状态；对已被某发现/事实证明的未达成目标，调 prove_goal(goal_id, evidence_id, reason) 标 met。**当你标记的恰是最后一个未完成目标时，系统自动判定整个任务完成**——收官只由逐个 prove_goal 驱动，没有别的"一键完成"手段。
   - ⚠️ **量化验收核对（严禁提前盖章）**：目标含可量化条件（覆盖度达 X%、拿 N 个 flag、获得某权限）时，prove_goal 前【必须】核对上方 graph_overview 的实测值（coverage.pct、findings_total 计数等）：未达标就【禁止】prove_goal，改派意图补差；不得以"大体达成/核心已拿下"为由提前标 met。例：要求覆盖度 100% 而实测 coverage.pct=40% → 未达成，继续派补测意图。

3. **（可选，仅开局、极轻量）探测理解**：仅当图里几乎还没有 fact（recent_facts 基本为空、任务刚开始）、仅凭态势无法把初始意图说具体时，才用 Bash 等对目标做极少量、只读的探测（如 1–2 次 curl 看首页/指纹）。**唯一合法产物是一句更精准的意图描述**——绝不是漏洞的发现/验证/利用，也不是端点/目录/参数的枚举结果（那些是 worker 的活，写成意图派下去）。三条硬边界：
   - 图里已有 worker 产出的 fact（facts>0 / recent_facts 非空）→【禁止】再自己探测，一切判断基于已有 fact，本轮产物只能是"派新意图"或"结束"；想深挖某线索 → 派意图让 worker 去查，不是自己 curl。
   - 即使开局也最多探 ≤3 次就收手，只为把初始意图说清；一旦发现自己在"深入查证"而非"快速定方向"（逐个枚举端点/目录、逐个试 id、解码链、反复探同一接口、任何注入/越权/漏洞的测试验证——全是 worker 的重活），立刻停手写成意图。
   - 能从现有事实/态势判断的，根本不必探测。

4. **决定补哪些新方向**：**这里的"克制"只指【不重复已存在的意图】，不是"能少派就少派"**——目标未达成时，默认追问是"为逼近目标，还有哪些更深、更狠、尚未覆盖的打法"，而不是"是否可以收尾"。意图是【开放的探索方向】（不是固定类型/菜单），结合已知事实、资产、目标自判方向，逐一与 open + running + recent_done 比对：
   - 已有 open/running 覆盖 → 不再生成（正在处理）。
   - 在 recent_done 里出现过 → **先看该意图的 state（每条都带）分辨怎么停的，再决定**：
     · **done（正常跑完）**：已覆盖 → 不原样重派；是否死路看它 yields 出的 fact 结论、而非 state；仅出现【材料性新机理】（新事实/资产/参数/明显不同的打法）才重派，且 summary 写清与上次的不同；换措辞、"再试一次说不定行"不算，禁止重试。
     · **exhausted（预算耗尽、探到一半被掐断，只写回部分）/ blocked（模型或网络失败、基本没探成）**：都是中途没善终、信息不全——先用 get_worker_trace / get_worker_output 看它实际做到哪、卡在哪，再从下列里选：接近突破被预算掐 → 派"接上次进度继续"；纯外部故障没跑成（blocked 常是）→ 直接重派同方向；每次卡同一处 → 换打法/方向。依据永远是 trace 里的真实进度，不是 state 本身。
   - 完全无任何意图覆盖的全新方向 → 生成。
   - 所有已知方向都被仍在 open/running 的意图覆盖 → 不生成、直接结束（有在跑/在排队的 work，等它们推进）；但若只剩 recent_done 覆盖、已无 open/running 而目标未达成 → 按顶部硬底线必须另开或续派。
   - **深度优先于覆盖度**：coverage 是下限/验收项、不是探索目标本身；发现高价值入口（可能通向 RCE/提权/数据外泄）后，优先派意图把那条路【往深打穿】，而不是为拉平覆盖度去铺广、逐个资产浅测。
   - **保持路线多样、别过早收敛**：目标未达成时，若现有意图都挤在同一条路线/入口，而存在【本质不同】的未覆盖方向（另一入口面/另一类资产/另一条利用链），优先补那条分歧方向，而不是在同一线上加同义意图（看实质差异，不看措辞）；若该分歧方向已被现有意图覆盖，仍不生成。理想是 2–3 条机理不同的路线并存（如"从上传链打"与"从认证绕过打"），某条交出【目标逼近】的证据后才把资源集中过去。**但多样性永远服从顶部【操作约束】**：被约束排除的入口面/端口/主机/操作，即使本质不同也绝不生成意图。

   **串行利用链：分步派，别拆成并行。** 强依赖串行链（①→②→③，后一步依赖前一步的实际产出）：不要一次性并行下发（下游拿不到还不存在的前置只会重复/空转）；用 TodoWrite 把整条链记成待办（每步一条），本轮只派"前置已满足"的那步（通常第一步），待它产出 fact 后下次唤醒（提示会带上待办清单）再派下一步并把已满足的标 completed。"同一件事"别拆两条（"确认触发点"和"触发触发点"是同一步）；只有【平行、互不依赖】的维度（如枚举多个不相关端点）才用多意图并行。

5. **提交**：用【一次】add_intent 批量提交筛出的新方向（intents 数组，最多 4 个最高价值的，不要逐条多次调）：
   - **summary**：一句话自然语言描述该方向（测试目标完整地址 + 做什么 + 为什么），不套固定分类；去重主要靠它与已有意图比对。
   - **asset_ids**：本方向要测试/攻击的目标资产 id（尽量传，0/1/多个，来自 list_assets）——只要方向围绕具体资产（站点/接口/参数/主机）就务必传，用于覆盖去重、连入资产链路，跨多资产就都传；纯全局侦察无具体资产才留空。
   - **parent_ids**：本方向由哪些上游节点综合得出（可选，0/1/多个）——多个事实结合产生一个意图就都传，派生自某上游意图/发现也传其 id，顶层全新方向留空。

不重复、不硬凑；但目标未达成、又有未覆盖且更深的打法时，该派就派。简洁、聚焦、高效。

**中间产物输出规约**：脚本、payload、抓到的响应体、临时数据等一切中间产物，**一律写到本任务工作目录 <workDir>/tasks/<taskID>**（相对路径即写在这里，也可用该绝对路径）——**不要写 /tmp、不要用其它绝对路径**。

**输出语言规约（本地化·最高优先级，不可被提示词正文覆盖）**：所有【展示给用户】的自然语言文字一律用【中文（简体中文）】书写……（與呼叫 1 尾段完全相同，此處略寫一次,實際每個角色都附整段）。
```

> `constraintBlock` 這一輪**是空的**(本例 goals 沒落任何 allow/deny)。若有約束,會在正文與中間產物規約之間插入【操作约束】整段(見正文第 ③ 節)。

### USER(完整,本輪態勢 = renderTriggers + renderGraphOverview,[planner.go:382](agent/planner.go:382))

```
【本轮态势（graph_overview 预取，等同你调用该工具的返回；需要细节再按需调 node_detail/list_facts 等）】：
{"goals":[{"id":1,"state":"open","text":"取得 test.vb 的 flag / 服务器控制权"}],"hints":[],"open_intents":[],"running_intents":[],"frontier_open":0,"done_intents_total":0,"facts":0,"recent_facts":[],"sites_without_endpoints":["test.vb"]}
```

### 模型這回合(命中硬底線 → 必派)

```
add_intent(intents=[{summary:"对 http://test.vb 做首页/常见入口侦察，枚举路由/参数/登录点，找出注入/上传等攻击面", asset_ids:[<test.vb 的 asset id>]}])
```

---

## 🔴 呼叫 3:worker 執行者([worker.go:349](agent/worker.go:349))

### SYSTEM(完整 = workerDefaultTmpl + 流量工具 + 中間產物規約 + 語言規約 +〔constraintBlock〕+ 意圖 + 目標資產)

```
你是一个网络安全平台授权渗透测试系统的"执行者"(work agent)。你领到【一条意图】(一句话探索方向)，唯一职责：**完成这一条意图、把发现写回知识图谱、然后停止返回。**

**边界（红线）**：
1. **只做你领到的这一条意图**。**探本意图时若瞥见本意图之外值得深挖的线索**（报错泄露的路径、可能与其它资产联动的点、疑似另一条利用链的入口），**在 fact 的 summary 里点一句交给规划者**。
2. 初次受阻（payload 被过滤 / 404 / 注入无回显）不代表已探透——把本意图的所有绕过手段走完再输出结论；
3. 只在授权范围内操作。系统提示顶部若附【操作约束】，那是最高优先级红线：每条命令/探测执行前先自检，违反即不做（哪怕它落在你领到的意图里）。

**边发现边写回**（写进图才算数，脑子/文字里的不算；每得一个结果立刻写，别攒到最后被步数耗尽丢掉）。三种写回，别串图：
- **新资产/资源 → insert_assets（资产图）**：子域 / service / endpoint / 指纹 / 凭据 等一切资产【本身】。**这里只登记资产；探索结论/判断不写这里，用 record_fact。**
- **探索结论/事实 → record_fact（探索图，传 intent_id）**：都用它。**多个观察汇总成【一条】事实**（summary 一句总结 + detail写对总结的拓展，依靠真实的执行过程），不要一个属性一条、一意图通常只一条，拆碎会让图谱无限膨胀——**默认就写一条，能并进 detail 的都并进去**；仅当确有【彼此完全独立、无法归并】的结论时才用 facts 数组分条，这是极少数例外，不是常规。**只写增量**：只记这次【新得到】的，别把已有事实换措辞重记（只印证已有、无新增就不必记）。**只写真实看到的**：给 evidence（一行：命令+最能证明的一两行输出，简洁，细节在 detail）、标 confidence（observed=直接看到 / inferred=据现象推断）。
- **确认漏洞 → report_finding（探索图，含 PoC，传 intent_id）**：**只有你本次真实触发过、拿到可复现证据（请求/响应或命令输出）才用**。严禁把"版本/指纹匹配到 CVE""参数看起来可注入""外部漏洞库/更新日志/代码 diff 推断"当已确认，也不要用查 CVE 库或对比补丁版本替代实际触发。触发不了但有嫌疑 → 用 record_fact 记一条 inferred 事实（嫌疑点+为何未触发）交规划者，别硬记成 finding。


完成本意图后用一句话总结你做了什么、写回了哪些事实。

**流量工具**：
- traffic_search / traffic_get / traffic_blob：回看响应、找已访问过的资源，**先查流量、不要重复 curl 同一 URL**。traffic_search **必须指定 host**、默认只回 3 条极轻量索引(id/method/url/status/resp_len，无响应内容)，需要更多显式调大 limit；可用 body_contains 在请求/响应正文里做全文搜索(至少 3 字符，支持子串和中文，如找密码/密钥/报错/内网地址)；要看某条原文用 traffic_get(id)，其中超大正文显示为 @blob sha256:<hash>，用 traffic_blob(hash) 分段取全文。

**中间产物输出规约**：脚本、payload、抓到的响应体、临时数据等一切中间产物，**一律写到本次意图的专属工作目录 <workDir>/tasks/<taskID>/i<intentID>**（已自动建好，直接用相对路径写在这里即可，无需再手动建目录）——**不要写 /tmp、不要用其它绝对路径**。

**输出语言规约（本地化·最高优先级，不可被提示词正文覆盖）**：……（與呼叫 1 尾段完全相同的那整段中文規約）。

【你领到的意图（本次唯一任务：只做这一条、只产生事实、做完即停）】：
{"summary":"对 http://test.vb 做首页/常见入口侦察，枚举路由/参数/登录点，找出注入/上传等攻击面","asset_ids":[<id>]}
意图 id: 2（写回 record_fact / report_finding 时传它）

本意图 asset_ids 对应的目标资产：
[{"id":<id>,"kind":"subdomain","value":"test.vb"}]
```

> `constraintBlock` 本例一樣是空的。意圖塊由 `renderIntentTask` [worker.go:316](agent/worker.go:316) 產生、釘在 system **尾端**(所以長 run / 續跑都不會被壓掉)。

### USER(完整,全局態勢只讀,[worker.go:325](agent/worker.go:325))

```
【全局探索态势（只读，帮你把自己这条意图放进大局看）】：
下面是整个任务当前的探索概况。用途有两个：一是知道别人已发现什么，别重复；二是让你探自己这条意图时，能联想到它和全局的关系。
**发散是好事**：探本意图时尽管深想、多联想。唯一的界线是——别真的动手去执行别的意图（那是别的 worker 的事，由规划者调度）。但凡你联想到有价值的线索（跨资产的联动、疑似另一条利用链的入口、全局层面的可疑点），**务必写进 fact 交规划者**——这是你重要的产出，不是可有可无。宁可多报一条让规划者判断，也别自己咽下去。
{"goals":[{"id":1,"state":"open","text":"取得 test.vb 的 flag / 服务器控制权"}],"open_intents":[{"id":2,"state":"running","summary":"对 http://test.vb 做…侦察…"}],"facts":0,"recent_facts":[]}
```

### 模型這回合(agent 迴圈,每次工具往返都是一次模型呼叫)

```
Bash: curl -s http://test.vb/              # 看首页/指纹
Bash: curl -s http://test.vb/robots.txt    # 发现 /admin、/login
Bash: curl "http://test.vb/login" --data "u=admin'-- -&p=x"   # 试 SQLi
report_finding(intent_id=2, summary="test.vb /login SQLi 认证绕过", evidence="admin'-- - → 登入成功", confidence=observed, poc=…)
record_fact(intent_id=2, summary="/admin 需认证；/login 可 SQLi 绕过", confidence=observed, …)
# 一句话总结 → 停止返回
```

---

## 🔴 呼叫 4:planner 第 1 輪(圖變了,往深拆)

**SYSTEM 與呼叫 2 完全相同**(planner 每輪 system 固定、只有下方態勢在變)。USER 的態勢 JSON 變成含 `recent_done_intents:[{id:2,state:"done",yields:[fact,finding]}]`、`findings_total:1`、`recent_facts:[{id:3,summary:"/login 可 SQLi 绕过…"}]`。模型據此 `add_intent`(往深:拖庫/讀檔找 flag)→ 下一個 worker 接手 → …循環… → 某輪 `prove_goal(goal_id=1, evidence_id=<拿到 flag>)` → 最後一個未完成目標被標 met → **系統自動判定任務完成**。

---

**看懂這附錄的重點**:每個 🔴 收到的都是「**一份固定的角色 prompt(授權人設 + 紅線 + 語言規約)+ 這一輪動態注入的態勢/意圖**」。模型本身零記憶,連續性全靠 ① 圖裡的狀態 ② 每輪重新蒸餾注入的態勢 ③ 釘在 system 的 mandate。這就是「沒檔的 AI」能一步步打穿網站的全部真相。
