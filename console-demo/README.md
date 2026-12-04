# ARTEX 簡化版 · C# console demo

把 ARTEX 的核心機制剝到最小，用一個單執行緒 console 程式呈現：

```
創 goal（一次 LLM 拆解）→ 圖狀態 ←→ planner 派意圖 / worker 寫事實（輪巡）
```

- **第一段 創 goal**：一句話目標 → 一次 LLM 呼叫拆成可驗收的子目標（對應 `agent/goals.go` 的 `DecomposeGoals`，只保留 `set_goals`，砍掉 `set_constraints` / `add_task_scope`）。
- **圖狀態**：`Graph` 裡三個 List —— `Goals` / `Intents` / `Facts`。planner 與 worker 從不直接對話，全靠這張圖溝通。
- **第二段 輪巡**：`while` 迴圈裡，planner 讀圖→`prove_goal` 判目標→`add_intent` 派意圖；worker 領一條意圖→跑 shell 命令→把觀察寫回 `Facts`。對應 `server/engine.go` 的 `plannerLoop` / `workerLoop`，但把 1 planner + 3 worker 的 goroutine、notify、心跳、去抖動全部壓成單執行緒循序處理。

「工具」（`set_goals` / `prove_goal` / `add_intent` / `bash`）在 demo 裡用「模型輸出 JSON、程式套用到圖」模擬，取代 ARTEX 的真實 function-calling。

## 執行

需要 .NET 8 SDK，以及一個 OpenAI `/chat/completions` 相容端點。

```powershell
$env:OPENAI_API_KEY = "sk-..."
# 可選：換供應商 / 本地模型
$env:OPENAI_BASE_URL = "https://api.openai.com/v1"
$env:OPENAI_MODEL    = "gpt-4o-mini"

dotnet run --project console-demo
```

然後輸入一句目標，例如：

```
對 http://localhost:8080 找出能拿到 admin 權限的漏洞
```

## 終止條件

輪巡在以下任一情況停止：

1. 所有 goal 都被 `prove_goal` 標為 met（= 任務完成）；
2. planner 某輪沒產出任何 open 意圖、而目標仍未達成（探索停擺）；
3. 達到 `MaxRounds`（預設 12，兜底）。

## ⚠️ 注意

worker 會在**本機實際執行** LLM 產生的 shell 命令（Windows 走 `cmd /c`，其餘走 `bash -c`）。請只對你有授權的目標、在隔離環境裡跑。常數 `MaxRounds` / `MaxWorkerTurns` 在 `Program.cs` 最上方可調。
