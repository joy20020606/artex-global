# ARTEX 呼叫鏈地圖(逐跳 call trace)

> **VSCode 版**：連結改用 `#L行號` 語法。在 VSCode 裡「開著本專案資料夾（C:\JOY\demo\artex-global）當 workspace」，用 Markdown 預覽（Ctrl+Shift+V）點連結就會跳到該行程式碼。給 Claude 應用程式用的原版是 artex-call-trace.md（連結用 `:行號`，在 Claude 視窗裡點）。

從「瀏覽器按 Create」一路追到「模型 HTTP POST」再回到「寫入 Postgres」,每一跳都附精確 `檔案:行號`(經二次開檔驗證)。

## 怎麼讀

- 每一跳 = `呼叫方` → `被呼叫方`,附 `path:line`。ARTEX 檔案的連結可點開;**norma** 檔案在 Go module cache(`~/go/pkg/mod/github.com/!autumn-27/norma@v0.4.4/`),以程式碼字體標示、不可點。
- **機制**:`直接`=一般呼叫 · `介面`=介面方法動態分派 · `goroutine`=開背景執行緒 · `查表分派`=名稱→handler 的 map 查表 · `HTTP`=網路請求 · `DB`=SQL · `設定`=存入欄位/func-field · `channel`=通道。
- **關鍵事實**:真正打模型的 HTTP 在外部 norma 的 `llm/retry.go:35`;tool 分派是 **map 查表 + 介面分派,沒有用 Go 反射**;worker/planner 拿的 `prov` 是一個 `taskLLMRuntime` 墊片,每輪才選真正的 provider。

---

## 一眼看懂:端到端主幹

### ① 前端送出 → Go 伺服器(步驟 1–2)

1. 按鈕 [page.tsx:3463](<web/src/app/(main)/function/tasks/page.tsx#L3463>) → `createTask()` [page.tsx:3207](<web/src/app/(main)/function/tasks/page.tsx#L3207>) → [api.ts:268](web/src/lib/api.ts#L268) → `post` [api.ts:282](web/src/lib/api.ts#L282) → `http` [api.ts:126](web/src/lib/api.ts#L126) → **fetch `/api/tasks`** [api.ts:129](web/src/lib/api.ts#L129)
2. Next 轉發 `next.config.mjs:39` → Go 伺服器 [main.go:135](main.go#L135) `ListenAndServe` → root mux `/api/` [server.go:1050](server/server.go#L1050) → `requireAuth` [auth.go:457](server/auth.go#L457) → 路由 `POST /api/tasks` [server.go:784](server/server.go#L784) → **handler** [createTask server.go:1572](server/server.go#L1572)
### ② 建檔 → 啟動引擎(步驟 3–6)

3. 建檔(存進資料庫,**此時還沒啟動**):[CreateTaskWithOptions server.go:1621](server/server.go#L1621) → [manager.go:906](server/manager.go#L906) → [db/tasks.go:163](db/tasks.go#L163) → **INSERT explorations**(用一筆 exploration 承載這個 task)[tasks.go:178](db/tasks.go#L178) + origin 節點 [tasks.go:191](db/tasks.go#L191)
4. 啟動:[launchTask goals.go:48](server/goals.go#L48) → `admitTask` [goals.go:119](server/goals.go#L119) → `admitTaskWhen` [goals.go:130](server/goals.go#L130) → `startAdmittedTask` [goals.go:247](server/goals.go#L247) → **`go` 背景** [goals.go:259](server/goals.go#L259) → `startTaskEngine` [goals.go:62](server/goals.go#L62)
5. 第0輪規劃:`createGoals` [goals.go:391](server/goals.go#L391)(自己一條 LLM 鏈)→ **`Engine.Run`** [engine.go:783](server/engine.go#L783)
6. 開背景 goroutine:**`go func()`** [engine.go:254](server/engine.go#L254) 啟動 → `plannerLoop` [engine.go:835](server/engine.go#L835) + `workerLoop`×3 [engine.go:951](server/engine.go#L951) + deadline 協調器 [engine_timeout.go:151](server/engine_timeout.go#L151)
### ③ 進 agent → 打模型(步驟 7–11)

7. Worker:`workerLoop` → `runWorkerStep` [engine.go:1000](server/engine.go#L1000) → `claimNext` [engine.go:1274](server/engine.go#L1274) → **搶 intent** `ClaimIntent` [exploration.go:1173](db/exploration.go#L1173) → `runIntent` [engine.go:1017](server/engine.go#L1017) → `Worker.Execute` [worker.go:349](agent/worker.go#L349)
8. 拿到 agent 實例(動態分派):`snapshotFor` [engine.go:756](server/engine.go#L756) → **呼叫 func-field** `e.resolve(t)` [engine.go:758](server/engine.go#L758) → 啟動時裝的閉包 [server.go:249](server/server.go#L249) → `agentsForTask` [task_llm.go:552](server/task_llm.go#L552) → bundle [task_llm.go:598](server/task_llm.go#L598)
9. 進 agent 迴圈:`agentcore.NewSession` [worker.go:497](agent/worker.go#L497) → **for 迴圈** `for ev := range s.Prompt` [capture.go:80](agent/capture.go#L80)
10. 選 provider(墊片):`w.prov` 是墊片 → `Stream` [task_llm.go:222](server/task_llm.go#L222) → `current()` [task_llm.go:110](server/task_llm.go#L110) → `providerForProfile` [task_llm.go:134](server/task_llm.go#L134) → 建真 provider [server.go:672](server/server.go#L672) → `NewProvider` [provider.go:256](agent/provider.go#L256) → `llm.NewProvider` [provider.go:283](agent/provider.go#L283)
11. 進 norma 打模型:`Session.Prompt` `agentcore/agentcore.go:441` → `loop.run` `harness/query.go:212` → **建 POST** `llm/retry.go:29` → **`HTTPClient.Do(req)`** `llm/retry.go:35` → 又繞回 ARTEX `RoundTrip` [provider.go:338](agent/provider.go#L338) → stdlib 送出 [provider.go:355](agent/provider.go#L355) ← **這就是 `call_LLM`**
### ④ 工具分派 → 寫回 DB(步驟 12–14)

12. 回來的 tool_use 分派(無反射):每個 handler 各開 goroutine **`go e.run(t)`** `harness/streaming.go:92` → `execOne` `harness/tools.go:29` → **map 查表** `reg.byName[name]` `tool/registry.go:30` → `CoreTool.Call` `tool/tool.go:98`
13. ARTEX 包裝鏈:`guarded` [assembly.go:91](agent/assembly.go#L91) → `metered` [tool_usage.go:36](server/tool_usage.go#L36) → `overridden` [toolcatalog.go:136](agent/toolcatalog.go#L136) → 基礎工具閉包 [tools.go:286](agent/tools.go#L286)
14. 寫回 DB:`record_fact`→`AddNode` [exploration.go:197](db/exploration.go#L197)→**INSERT exploration_nodes** [exploration.go:205](db/exploration.go#L205);`report_finding`→`RecordFinding` [finding_traffic.go:411](db/finding_traffic.go#L411)→**INSERT findings** [finding_traffic.go:385](db/finding_traffic.go#L385);`add_intent`→`AddIntent` [exploration.go:220](db/exploration.go#L220)+連邊 `Link` [exploration.go:259](db/exploration.go#L259);`insert_assets`→`Upsert*` [assets.go:255](db/assets.go#L255)→**INSERT assets** [assets.go:284](db/assets.go#L284)

---

## 黑箱視圖:我呼叫 → 拿回什麼

只看「呼叫某函式 → 它回我什麼」,內部步驟標 `(內部)` / `(外部 norma)` 不展開。

### 建立任務(建檔 → 准入)

| 呼叫 | 回傳 | 內部(不展開) |
|------|------|--------------|
| `api.createTask(input)` [api.ts:268](web/src/lib/api.ts#L268) | `Task` | 送 `POST /api/tasks`、帶 Bearer token |
| `createTask(req)` [server.go:1572](server/server.go#L1572) | `201 + taskDTO` | 驗證 → 建任務 → launchTask |
| `manager.CreateTaskWithOptions()` [manager.go:906](server/manager.go#L906) | 建好的 `Task` | (內部)開交易 INSERT explorations + origin 節點 |
| `admitTask(t)` [goals.go:119](server/goals.go#L119) | 「已啟動 / 已排隊」 | (內部)並發上限判斷;排隊見展開版 C2 |
| `createGoals(t)` [goals.go:391](server/goals.go#L391) | `[]Goal` | (內部)一次 LLM 目標分解 |

### 執行引擎內部(搶 intent → 執行)

| 呼叫 | 回傳 | 內部(不展開) |
|------|------|--------------|
| `Engine.Run(t)` [engine.go:783](server/engine.go#L783) | 無(啟動後背景跑) | **開一組 goroutine:1 planner + 3 worker + 0/1 deadline** |
| `snapshotFor(t)` [engine.go:756](server/engine.go#L756) | 該 task 的 `(Planner, Worker)` | (內部)func-field 動態解析到每 task 專屬實例 |
| `claimNext()` [engine.go:1274](server/engine.go#L1274) | 一條 `intent` | (內部)原子 `UPDATE state='running'` 搶單 |
| `Worker.Execute(intent)` [worker.go:349](agent/worker.go#L349) | 收場理由 | (內部)跑下面的 agent 迴圈 |

### 呼叫模型 + 寫回 DB

| 呼叫 | 回傳 | 內部(不展開) |
|------|------|--------------|
| `prov.Stream(req)`(墊片)[task_llm.go:222](server/task_llm.go#L222) | model 事件串 | (內部)`current()` 每輪選真 provider |
| `Session.Prompt(input)`(ARTEX 邊界 [capture.go:80](agent/capture.go#L80)) | model-turn 事件串(text / **tool_use** / result) | **(外部 norma)** 真正 HTTP POST、tool 名稱查表分派都在裡面,不展開 |
| `CoreTool.Call(input)` → 基礎工具 [tools.go:286](agent/tools.go#L286) | 工具 `Result` | (內部)guard / 計量 / 預設值幾層包裝 |
| `providerForProfile(id)` [server.go:672](server/server.go#L672) | `(Provider, Config)` | (內部)讀 llm_profiles、建 http.Client、包 llmrec |
| `AddNode()` / `RecordFinding()` / `Upsert*()` / `Link()` [exploration.go:197](db/exploration.go#L197) | 寫入的 `id` | (內部)INSERT + commit |

> 以上就是「我呼叫他、他給我什麼」的層級。下面的展開版把 `(內部)` / `(外部)` 的步驟也逐跳列出來,**只在你想深追某一段時才看**,平常可略過。

---

## 分層逐跳明細(展開版 — 參考用,想深追才看)

### A. 介面 → Go 進程(實體傳輸)

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `<Button onClick>` [page.tsx:3463](<web/src/app/(main)/function/tasks/page.tsx#L3463>) → `createTask()` [page.tsx:3207](<web/src/app/(main)/function/tasks/page.tsx#L3207>) | 直接 | 點 Create,驗證 description/goal 後組 payload |
| 2 | `createTask()` [page.tsx:3220](<web/src/app/(main)/function/tasks/page.tsx#L3220>) → [api.createTask api.ts:268](web/src/lib/api.ts#L268) | 直接 | 傳 camelCase 表單欄位 |
| 3 | [api.ts:282](web/src/lib/api.ts#L282) → `post` [api.ts:213](web/src/lib/api.ts#L213) | 直接 | 轉成 snake_case body,path `/tasks` |
| 4 | [post api.ts:214](web/src/lib/api.ts#L214) → `http` [api.ts:126](web/src/lib/api.ts#L126) | 直接 | 設 POST、JSON.stringify |
| 5 | [http api.ts:129](web/src/lib/api.ts#L129) → **fetch `/api/tasks`** | HTTP | 帶 `Authorization: Bearer`(localStorage `artex_token`) |
| 6 | fetch → `next.config.mjs:39` rewrites | HTTP | `next dev` 轉發到 `http://localhost:8787`;embed build 為同源 |
| 7 | rewrite → [main.go:135](main.go#L135) `ListenAndServe` | HTTP | Go `http.Server` Addr=`127.0.0.1:8787`([main.go:57](main.go#L57)) |
| 8 | [Handler() main.go:128](main.go#L128) → root mux `/api/` [server.go:1050](server/server.go#L1050) | HTTP | `cors(requireAuth(mux))`;非 `/api` 走 webuiHandler |
| 9 | [cors server.go:1048](server/server.go#L1048) → `requireAuth` [auth.go:457](server/auth.go#L457) | HTTP | 僅 `/api/auth/*`、`/api/health` 免認證;其餘驗 token |
| 10 | 路由 `POST /api/tasks` [server.go:784](server/server.go#L784) → [createTask server.go:1572](server/server.go#L1572) | 直接 | Go 1.22 method+pattern 路由 |

### B. 建任務 handler → 建檔(寫進資料庫,尚未啟動)

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | [createTask server.go:1574](server/server.go#L1574) → `createTaskReq` [server.go:1555](server/server.go#L1555) | 直接 | decode JSON,驗 profile/來源任務/公司/intercept |
| 2 | [server.go:1621](server/server.go#L1621) → `CreateTaskWithOptions` [manager.go:906](server/manager.go#L906) | 直接 | 持久化 + 註冊到 m.tasks/m.active |
| 3 | [manager.go:911](server/manager.go#L911) → [db/tasks.go:163](db/tasks.go#L163) | 直接 | 委派 db 層 |
| 4 | **INSERT explorations** [tasks.go:178](db/tasks.go#L178) → **INSERT exploration_nodes(origin)** [tasks.go:191](db/tasks.go#L191) | DB | 開交易、建 exploration + origin fact 節點 |
| 5 | [server.go:1643](server/server.go#L1643) → `launchTask` [goals.go:48](server/goals.go#L48) | 直接 | 建完就 `launchTask`,隨即回 201(1644) |

### C. 准入 → 背景 goroutine 啟動

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `launchTask` [goals.go:57](server/goals.go#L57) → `admitTask` [goals.go:119](server/goals.go#L119) | 直接 | seed 後進並發准入 |
| 2 | `admitTask` [goals.go:120](server/goals.go#L120) → `admitTaskWhen` [goals.go:130](server/goals.go#L130) | 直接 | concMu 鎖下判並發上限 |
| 3 | `admitTaskWhen` [goals.go:233](server/goals.go#L233) → `startAdmittedTask` [goals.go:247](server/goals.go#L247) | 直接 | 有空位就啟動(無則入佇列,見 C2) |
| 4 | **`go func()`** [goals.go:259](server/goals.go#L259) → `startTaskEngine` [goals.go:62](server/goals.go#L62) | goroutine | 第1個背景 goroutine,不阻塞 UI |
| 5 | `startTaskEngine` [goals.go:85](server/goals.go#L85) → **`Engine.Run`** [engine.go:783](server/engine.go#L783) | 直接 | 先 createGoals(見 D),再啟引擎 |
| 6 | `Engine.Run` [engine.go:790](server/engine.go#L790) → `registerTaskRoutines` [engine.go:240](server/engine.go#L240) | 直接 | `started.LoadOrStore` 去重;WaitGroup Add(1+workers),workers 預設 3([manager.go:288](server/manager.go#L288)) |
| 7 | [engine.go:798](server/engine.go#L798) → **`go func()`** [engine.go:254](server/engine.go#L254) → `plannerLoop` [engine.go:835](server/engine.go#L835) | goroutine | 第2個 goroutine(規劃) |
| 8 | [engine.go:801](server/engine.go#L801)(`for i<workers`)→ **`go func()`** [engine.go:254](server/engine.go#L254) → `workerLoop` [engine.go:951](server/engine.go#L951) | goroutine | 第3~N 個 goroutine(預設 3 個 worker) |
| 9 | [engine.go:803](server/engine.go#L803) → `startDeadlineCoordinator` [engine_timeout.go:131](server/engine_timeout.go#L131) → **`go func()`** [engine_timeout.go:146](server/engine_timeout.go#L146) → `deadlineCoordinator` [engine_timeout.go:151](server/engine_timeout.go#L151) | goroutine | 第N+1 個(僅 TimeoutSeconds>0) |

> 證明:**一個 task = 1 planner + 預設 3 worker + 0/1 deadline 的一組背景 goroutine**,三種 `go` 語句物理上都在 [engine.go:254](server/engine.go#L254) 那一行(閉包綁各自 loop)。

### C2. 並發佇列:排隊的 task 之後怎麼被啟動(deferred 分支)

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `admitTaskWhen` shouldQueue [goals.go:194](server/goals.go#L194) → queued return [goals.go:231](server/goals.go#L231) | 直接 | 沒空位:裝 Pause 屏障、persist queued 行、emit「排隊中」、回 queued=true |
| 2 | `occupiesConcurrencySlot` [goals.go:88](server/goals.go#L88) → `runningTaskCount` [goals.go:106](server/goals.go#L106) | 直接 | **槽位隱式釋放**:task 一 settle 就不再被計數(無顯式 decrement) |
| 3 | `Scheduler.Run` 每 5s tick [scheduler.go:41](server/scheduler.go#L41) → `reconcileConcurrency` [goals.go:273](server/goals.go#L273) | goroutine | 定時補位 |
| 4 | FIFO 排序 [goals.go:312](server/goals.go#L312) → 補位迴圈 [goals.go:337](server/goals.go#L337) | 直接 | 依 QueuedAt 排,slots = 上限 − runningTaskCount |
| 5 | `ApplyTaskAdmission` [goals.go:359](server/goals.go#L359) → `startAdmittedTask` [goals.go:247](server/goals.go#L247) | 直接 | 清 queued 旗標、交給引擎 |
| 6 | `startAdmittedTask` [goals.go:247](server/goals.go#L247) → `go startTaskEngine` / `engine.Run` [goals.go:261](server/goals.go#L261) | goroutine | 排隊 task 正式開跑 |

### D. 第0輪目標分解(createGoals)自己的 LLM 鏈

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `startTaskEngine` [goals.go:69](server/goals.go#L69) → `createGoals` [goals.go:391](server/goals.go#L391) | 直接 | 先分解目標(UI 顯示在 plan 分頁) |
| 2 | `createGoals` [goals.go:406](server/goals.go#L406) → `goalRuntime`(agentKey="goals") [task_llm.go:558](server/task_llm.go#L558) | 設定 | 取 goals 角色的墊片 |
| 3 | [goals.go:407](server/goals.go#L407) → `DecomposeGoalsWithProvider` [agent/goals.go:126](agent/goals.go#L126) | 直接 | 傳墊片當 provider |
| 4 | [agent/goals.go:168](agent/goals.go#L168) → `captureRun` [capture.go:28](agent/capture.go#L28) | 直接 | 組 `agentcore.Options{Provider:goalRuntime}`,工具 set_goals/set_constraints |
| 5 | `captureRun` [capture.go:29](agent/capture.go#L29) → `Session.Prompt` `agentcore/agentcore.go:441` | 直接 | 進 norma 一次性分解 |
| 6 | `Session.Prompt` `agentcore.go:491` → `Query/withDefaults` `harness/query.go:190` | 介面 | `CallModel = Provider.Stream`,接到墊片 |
| 7 | 墊片 `Stream` [task_llm.go:222](server/task_llm.go#L222) → `selection.provider.Stream` [task_llm.go:306](server/task_llm.go#L306) | HTTP | 選定 profile 的真 provider 打模型 |

### E. Planner 迴圈 → 丟 intents → 寫邊

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `Engine.Run` [engine.go:798](server/engine.go#L798) → `plannerLoop` [engine.go:835](server/engine.go#L835) | goroutine | 心跳計時器 + 事件喚醒 select |
| 2 | select [engine.go:940](server/engine.go#L940) → `runRound` 閉包 [engine.go:844](server/engine.go#L844) | channel | `<-t.notify`(邊變化)或 `<-heartbeat`,debounce 成一回合 |
| 3 | `runRound` [engine.go:915](server/engine.go#L915) → `Planner.Plan` [planner.go:355](agent/planner.go#L355) | 直接 | 過 guard + BeginLLMCall 後呼叫 |
| 4 | `Planner.Plan` [planner.go:465](agent/planner.go#L465) → `captureRun` [capture.go:28](agent/capture.go#L28) | 直接 | 組 ToolSet(含 add_intent)+ 圖總覽輸入 |
| 5 | `captureRunSession` [capture.go:80](agent/capture.go#L80) → `agentcore.Session.Prompt`(norma) | HTTP | agent 迴圈 + 模型 HTTP(見 H) |
| 6 | norma tool runner → `addIntent` handler [tools.go:1101](agent/tools.go#L1101) | 查表分派 | 模型呼 add_intent,名稱查表進 ARTEX handler |
| 7 | handler [tools.go:1117](agent/tools.go#L1117) → `addOneIntent` [tools.go:1032](agent/tools.go#L1032) | 直接 | 驗父錨點、預設 priority 5 |
| 8 | `addOneIntent` [tools.go:1071](agent/tools.go#L1071) → `AddIntent`→`AddNode` [exploration.go:220](db/exploration.go#L220) | DB | **INSERT exploration_nodes(intent)** [exploration.go:205](db/exploration.go#L205) |
| 9 | `addOneIntent` [tools.go:1078](agent/tools.go#L1078) → **寫邊** `Link` [exploration.go:259](db/exploration.go#L259) | DB | **INSERT exploration_edges**(derived_from)[exploration.go:261](db/exploration.go#L261) |

### F. Worker 迴圈 → Execute → for 迴圈 → call_LLM

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `workerLoop` [engine.go:989](server/engine.go#L989) → `runWorkerStep` [engine.go:1000](server/engine.go#L1000) | 直接 | 每圈搶一條 intent |
| 2 | `runWorkerStep` [engine.go:1001](server/engine.go#L1001) → `claimNext` [engine.go:1274](server/engine.go#L1274) → `ClaimIntent` [exploration.go:1173](db/exploration.go#L1173) | DB | 原子 `UPDATE ... state='running'`,搶到才算擁有 |
| 3 | `runWorkerStep` [engine.go:1006](server/engine.go#L1006) → `runIntent` [engine.go:1017](server/engine.go#L1017) → `Worker.Execute` [worker.go:349](agent/worker.go#L349) | 直接 | 包 BeginLLMCall/EndLLMCall |
| 4 | `Worker.execute` [worker.go:497](agent/worker.go#L497) → `agentcore.NewSession`(norma) | 直接 | 組 Options(含 `w.prov` 墊片) |
| 5 | `captureRunSession` [capture.go:80](agent/capture.go#L80) → `Session.Prompt`(norma) | 直接 | **THE for 迴圈**:`for ev := range s.Prompt` |
| 6 | norma `HTTPClient.Do` `llm/retry.go:35` → **`RoundTrip`** [provider.go:338](agent/provider.go#L338) | HTTP | **call_LLM**:繞回 ARTEX quotaAware 傳輸 |
| 7 | `RoundTrip` [provider.go:355](agent/provider.go#L355) → stdlib `http.Transport` | HTTP | 真正把 HTTPS POST 送上 socket |

### F2. engine ↔ 每個 task 的 Planner/Worker 實例綁定(func-field 動態分派)

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | 啟動 `newServer` [server.go:249](server/server.go#L249) → `SetAuthoritativeAgentResolver` [engine.go:748](server/engine.go#L748) | 直接 | 裝「權威 task 路由」閉包 |
| 2 | setter [engine.go:749](server/engine.go#L749) → `resolve` func-field [engine.go:165](server/engine.go#L165) | 設定 | `e.resolve = fn`;引擎不持有具體 Planner/Worker |
| 3 | `plannerLoop` [engine.go:855](server/engine.go#L855) / `workerLoop` [engine.go:958](server/engine.go#L958) → `snapshotFor` [engine.go:756](server/engine.go#L756) | goroutine | 迴圈內取自己的 agent |
| 4 | **呼叫 func-field** `e.resolve(t)` [engine.go:758](server/engine.go#L758) → 裝好的閉包 [server.go:249](server/server.go#L249) | 直接 | 動態分派點 |
| 5 | 閉包 [server.go:253](server/server.go#L253) → `agentsForTask` [task_llm.go:552](server/task_llm.go#L552) | 直接 | 取(或惰性建+快取)該 task 的 agent bundle |
| 6 | `agentsForTask` [task_llm.go:598](server/task_llm.go#L598) → `taskAgentBundle{pl,wk}` [task_llm.go:600](server/task_llm.go#L600) | 直接 | `NewWorker`[:564] / `NewPlanner`[:574] 建具體實例,快取 |

### F3. taskLLMRuntime 墊片(把 LLM 呼叫接到 provider-build)

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `workerRuntime` [task_llm.go:560](server/task_llm.go#L560) → `NewWorker(runtime,...)` [task_llm.go:564](server/task_llm.go#L564) | 直接 | 墊片當 provider 傳進去 |
| 2 | `NewWorker` [worker.go:156](agent/worker.go#L156) → 存 `Worker.prov` [worker.go:56](agent/worker.go#L56) | 直接 | planner 雙胞胎:`NewPlanner`[planner.go:51](agent/planner.go#L51) |
| 3 | `Worker.Run` → `Options{Provider: w.prov}` [worker.go:430](agent/worker.go#L430) | 直接 | 把墊片交給 agentcore 迴圈 |
| 4 | agentcore 呼 `Provider.Stream` → 墊片 `Stream` [task_llm.go:222](server/task_llm.go#L222) | 介面 | **動態分派**:解析到墊片 |
| 5 | 墊片 [task_llm.go:222](server/task_llm.go#L222) → `current()` [task_llm.go:110](server/task_llm.go#L110) | 直接 | 每輪選本角色跑哪個 provider |
| 6 | `current()` [task_llm.go:134](server/task_llm.go#L134) → `providerForProfile` [server.go:672](server/server.go#L672) | 直接 | **接到 G**:每輪建/取真 provider |

### G. LLM profile(DB)→ 建真 provider

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | 墊片 `current()` [task_llm.go:134](server/task_llm.go#L134) → `providerForProfile` [server.go:672](server/server.go#L672) | 直接 | 引擎側入口 |
| 2 | [server.go:680](server/server.go#L680) → `loadProfileConfig` [server.go:604](server/server.go#L604) | 直接 | cache miss 時載設定 |
| 3 | [server.go:605](server/server.go#L605) → `ProfileByID` [config.go:126](db/config.go#L126) | 直接 | 讀整列(含 api_key) |
| 4 | `ProfileByID` [config.go:128](db/config.go#L128) → `scanProfile` [config.go:88](db/config.go#L88) | DB | `SELECT ... FROM llm_profiles WHERE id=$1` |
| 5 | `loadProfileConfig` [server.go:609](server/server.go#L609) → `ConfigFrom` [provider.go:198](agent/provider.go#L198) | 直接 | 組 `agent.Config`;無 api_key 則 ok=false |
| 6 | `providerForProfile` [server.go:684](server/server.go#L684) → `NewProvider` [provider.go:256](agent/provider.go#L256) | 直接 | Config → llm.Provider |
| 7 | `NewProvider` [provider.go:257](agent/provider.go#L257) → `quotaAwareHTTPClient` [provider.go:400](agent/provider.go#L400) | 直接 | 建帶配額/代理的 http.Client |
| 8 | `NewProvider` [provider.go:283](agent/provider.go#L283) → `llm.NewProvider`(norma) | HTTP | 端點 `/v1/messages`[provider.go:224](agent/provider.go#L224) 或 `/chat/completions`[:210];**跨入 norma** |
| 9 | [server.go:691](server/server.go#L691) → `llmrec.Wrap` [llmrec.go:81](llmrec/llmrec.go#L81) | 直接 | 包一層記 token/花費 |
| 10 | 存快取 + log「built provider for LLM profile」[server.go:703](server/server.go#L703) | 直接 | 回 (prov,cfg) 給 planner/worker |

### H. norma 內部:turn 迴圈 + tool_use 名稱→handler 查表 + per-handler goroutine

> 以下在 Go module cache:`github.com/!autumn-27/norma@v0.4.4/`(**不可點**)。

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `Session.Prompt` `agentcore/agentcore.go:441` → `harness.Query` `agentcore.go:526` | 直接 | 建 QueryInput(Tools=registry) |
| 2 | `harness.Query` → `loop.run` `harness/query.go:212` | 直接 | turn 迴圈,帶 `sem` 限併發 |
| 3 | `loop.CallModel` `query.go:822` → **建 POST** `llm/retry.go:29` | HTTP | `http.NewRequestWithContext(POST, url)` |
| 4 | **`cfg.HTTPClient.Do(req)`** `llm/retry.go:35` | HTTP | 真正送出模型請求(此 client 就是 ARTEX 的 quotaAware) |
| 5 | 收到 tool_use → `exec.add` `harness/streaming.go:53` | 直接 | 排入待執行佇列 |
| 6 | `processQueue` → **`go e.run(t)`** `harness/streaming.go:92` | goroutine | **每個 tool handler 各開一個 goroutine**(sem 限量) |
| 7 | `run` → `execOne` `harness/tools.go:29` | 查表分派 | `Tools.Get(use.Name)` 精確字串查表 |
| 8 | `Get` → **`r.byName[name]`** `tool/registry.go:30` | 查表分派 | **map[string]CoreTool,無大小寫折疊、無反射** |
| 9 | → `CoreTool.Call` `tool/tool.go:98` | 介面 | 介面方法分派到實際 handler |

### I. tool 分派進 ARTEX(包裝鏈)

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 1 | `guardedTool.Call` [assembly.go:91](agent/assembly.go#L91) → `meteredTool.Call` [tool_usage.go:36](server/tool_usage.go#L36) | 介面 | 最外層 recover panic;記 ToolUsage |
| 2 | `meteredTool.Call` [tool_usage.go:47](server/tool_usage.go#L47) → `overriddenTool.Call` [toolcatalog.go:136](agent/toolcatalog.go#L136) | 介面 | 注入 schema 預設值 |
| 3 | `overriddenTool.Call` [toolcatalog.go:137](agent/toolcatalog.go#L137) → 基礎工具 `Run` 閉包 [tools.go:286](agent/tools.go#L286) | 介面 | 真正的工具 Go 邏輯 |

> ARTEX 包裝順序:`guarded( alias( meter( decorate( 基礎 ) ) ) )`;別名層 [toolcatalog.go:267](agent/toolcatalog.go#L267) 專門修 CamelCase→snake_case,因為下游查表是精確比對。

### J. 寫回 Postgres(三條回寫子鏈)

| # | 從 → 到 | 機制 | 做什麼 |
|---|--------|------|-------|
| 資產 | `insert_assets` switch [tools_insert.go:256](agent/tools_insert.go#L256) → `UpsertRootDomain`(等 7 種)[assets.go:255](db/assets.go#L255) → **INSERT assets** [assets.go:284](db/assets.go#L284) | DB | taskID 由程式權威帶入 |
| 事實 | `record_fact` [tools.go:1386](agent/tools.go#L1386) → `recordOneFact`→`AddNode` [exploration.go:197](db/exploration.go#L197) → **INSERT exploration_nodes** [exploration.go:205](db/exploration.go#L205) + 連邊 `Link` [exploration.go:261](db/exploration.go#L261) | DB | intent→yields→fact |
| 漏洞 | `report_finding` [tools.go:1259](agent/tools.go#L1259) → `FindingRecorder.Record` [finding_recorder.go:11](agent/finding_recorder.go#L11)(或 fallback `RecordFinding` [finding_traffic.go:411](db/finding_traffic.go#L411)) → **INSERT findings** [finding_traffic.go:385](db/finding_traffic.go#L385) | DB | 同交易內寫 finding 節點 + 錨點 + 邊 + findings 記錄 |

---

## 關鍵結論

1. **你問的 `call_LLM`**:ARTEX 在 [capture.go:80](agent/capture.go#L80) / [worker.go:497](agent/worker.go#L497) 交棒給 norma;真正的 HTTP POST 在 norma `llm/retry.go:35`,但那個 http.Client 是 ARTEX 的,所以**又繞回** [provider.go:338](agent/provider.go#L338) → [:355](agent/provider.go#L355) 才送出。
2. **沒有 Go 反射**:tool_use→handler 是 `tool/registry.go:30` 的 **map 精確查表** + `tool/tool.go:98` 介面分派。整段 `agent/`、`server/` 裡 `reflect.` 零命中。
3. **一個 task = 一組 goroutine**:1 planner + 預設 3 worker + 0/1 deadline,全在 [engine.go:254](server/engine.go#L254) 那一行 `go func()` 物理啟動。norma 內部**每個 tool handler 又各開一個 goroutine**(`streaming.go:92`)。
4. **兩層動態分派容易被忽略**:(a) 引擎用 func-field `e.resolve` [engine.go:758](server/engine.go#L758) 才拿到每個 task 的 Planner/Worker;(b) worker/planner 的 `prov` 是 `taskLLMRuntime` 墊片,每輪經 `current()` [task_llm.go:110](server/task_llm.go#L110) 才選真 provider。這兩處是 segment F/E 與 G 接起來的真正接縫。

## 邊界 / 備註

- **norma** = `github.com/Autumn-27/norma v0.4.4`(go.mod),turn 迴圈、模型 HTTP、tool 查表分派都在它裡面;上表 H 的行號取自本機 module cache,換版本可能位移。
- 前端 `page.tsx` 路徑含路由群組資料夾 `(main)`,括號會切斷一般 markdown 連結,已改用角括號跳脫形式 `[..](<...(main)...>)`,應可點開;若你的檢視器仍開不了,直接用路徑 `web/src/app/(main)/function/tasks/page.tsx:3463` 開。`api.ts`、Go 檔都無此問題。
- 所有 ARTEX 行號經二次開檔驗證(14 段 confidence 全 high);少數經修正(如 norma `NewSession` 在 agentcore.go:252、`Session.Prompt` 在 :441)。
