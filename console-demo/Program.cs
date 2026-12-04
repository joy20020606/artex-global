// ARTEX 簡化版 · C# console demo
//
// 忠於 ARTEX 的「創 goal + 繞著圖輪巡」機制，但砍掉所有生產環境的併發/安全/度量骨架：
//   第一段  創 goal：一次 LLM 拆解（對應 agent/goals.go 的 DecomposeGoals，只保留 set_goals）
//   第二段  輪巡  ：planner 讀圖→判目標→派意圖，worker 領意圖→跑命令→寫事實
//                   （對應 server/engine.go 的 plannerLoop / workerLoop，壓成單執行緒 while）
//   中間    圖狀態：planner 與 worker 從不直接對話，全靠這張圖（Goals / Intents / Facts）溝通
//
// 這裡的「工具」（set_goals / prove_goal / add_intent / bash）在 demo 裡用「模型輸出 JSON、我們套用到圖上」
// 來模擬，取代 ARTEX 的真實 function-calling —— 這是最忠實的簡化。

using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

await App.RunAsync();


// ───────────────────────── 圖狀態（共享記憶）─────────────────────────

sealed class Goal   { public int Id; public string Text = ""; public bool Met; public string? MetReason; }
sealed class Intent { public int Id; public string Summary = ""; public string State = "open"; } // open | running | done
sealed class Fact   { public int Id; public string Summary = ""; public int FromIntentId; }

sealed class Graph
{
    public readonly List<Goal> Goals = new();
    public readonly List<Intent> Intents = new();
    public readonly List<Fact> Facts = new();
    int _g, _i, _f;

    public Goal AddGoal(string text) { var x = new Goal { Id = ++_g, Text = text }; Goals.Add(x); return x; }
    public Intent AddIntent(string summary) { var x = new Intent { Id = ++_i, Summary = summary }; Intents.Add(x); return x; }
    public Fact AddFact(string summary, int fromIntentId) { var x = new Fact { Id = ++_f, Summary = summary, FromIntentId = fromIntentId }; Facts.Add(x); return x; }

    public IEnumerable<Intent> Open => Intents.Where(i => i.State == "open");
    public bool HasOpenGoal => Goals.Any(g => !g.Met);
    public bool AllGoalsMet => Goals.Count > 0 && Goals.All(g => g.Met);
}


// ───────────────────────── 模型輸出的 JSON 契約（= 工具呼叫）─────────────────────────

sealed class DecomposeOut { public List<string> goals { get; set; } = new(); }
sealed class ProveItem { public int goal_id { get; set; } public string reason { get; set; } = ""; }
sealed class PlanOut { public List<ProveItem> prove { get; set; } = new(); public List<string> intents { get; set; } = new(); }
sealed class WorkerStep
{
    public string action { get; set; } = "";       // "bash" | "done"
    public string? cmd { get; set; }                // action=bash
    public List<string>? facts { get; set; }        // action=done
    public string? finding { get; set; }            // action=done，有漏洞才填
    public string? conclusion { get; set; }         // action=done
}


// ───────────────────────── LLM client（OpenAI /chat/completions 相容）─────────────────────────

readonly record struct Msg(string Role, string Content);

sealed class Llm
{
    readonly HttpClient _http;
    readonly string _model;

    Llm(HttpClient http, string model) { _http = http; _model = model; }

    public static Llm? FromEnv()
    {
        var key = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1";
        var model = Environment.GetEnvironmentVariable("OPENAI_MODEL") ?? "gpt-4o-mini";
        if (string.IsNullOrWhiteSpace(key))
        {
            Console.Error.WriteLine("請先設定環境變數 OPENAI_API_KEY（可選 OPENAI_BASE_URL / OPENAI_MODEL）。");
            return null;
        }
        var http = new HttpClient { BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(120) };
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", key);
        Console.WriteLine($"[LLM] base={baseUrl}  model={model}");
        return new Llm(http, model);
    }

    public async Task<string> CompleteAsync(IEnumerable<Msg> messages)
    {
        var payload = new
        {
            model = _model,
            temperature = 0.2,
            messages = messages.Select(m => new { role = m.Role, content = m.Content }).ToArray(),
        };
        using var resp = await _http.PostAsJsonAsync("chat/completions", payload);
        if (!resp.IsSuccessStatusCode)
        {
            var body = await resp.Content.ReadAsStringAsync();
            throw new Exception($"LLM HTTP {(int)resp.StatusCode}: {App.Truncate(body, 500)}");
        }
        var doc = await resp.Content.ReadFromJsonAsync<JsonElement>();
        return doc.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString() ?? "";
    }
}


// ───────────────────────── 主流程 ─────────────────────────

static class App
{
    const int MaxRounds = 12;        // 輪巡上限（兜底，防跑不停）
    const int MaxWorkerTurns = 6;    // 單一 worker 的 agent 步數上限（對應 ARTEX 的 MaxTurns）

    static readonly JsonSerializerOptions JParse = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };
    static readonly JsonSerializerOptions JPrint = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // 不要把中文轉成 \uXXXX
    };

    public static async Task RunAsync()
    {
        Console.OutputEncoding = Encoding.UTF8;

        var llm = Llm.FromEnv();
        if (llm is null) return;

        Console.Write("\n輸入滲透測試目標（一句話，例：對 http://localhost:8080 找出能拿到 admin 的漏洞）：\n> ");
        var goalText = (Console.ReadLine() ?? "").Trim();
        if (goalText.Length == 0) { Warn("沒有輸入目標，結束。"); return; }

        var g = new Graph();

        // ── 第一段：創 goal（一次 LLM 拆解）──
        Section("創 GOAL · 目標拆解（一次 LLM 呼叫）");
        List<string> goals;
        try { goals = await Decompose(llm, goalText); }
        catch (Exception ex) { Warn("拆解失敗：" + ex.Message); return; }
        if (goals.Count == 0) { Warn("拆解沒產出任何目標，結束。"); return; }
        foreach (var t in goals) { var goal = g.AddGoal(t); Ok($"  goal #{goal.Id}: {goal.Text}"); }

        // ── 第二段：輪巡（planner / worker 繞著圖轉）──
        int round = 0;
        while (g.HasOpenGoal && round < MaxRounds)
        {
            round++;
            Section($"第 {round} 輪 · PLANNER（讀態勢 → 判目標 → 派意圖）");
            PlanOut plan;
            try { plan = await Planner(llm, g); }
            catch (Exception ex) { Warn("planner 失敗：" + ex.Message); break; }

            foreach (var pr in plan.prove)
            {
                var goal = g.Goals.FirstOrDefault(x => x.Id == pr.goal_id && !x.Met);
                if (goal != null) { goal.Met = true; goal.MetReason = pr.reason; Ok($"  ✔ prove_goal #{goal.Id}: {pr.reason}"); }
            }
            foreach (var s in plan.intents.Take(4))
            {
                if (string.IsNullOrWhiteSpace(s)) continue;
                var it = g.AddIntent(s.Trim());
                Info($"  + add_intent #{it.Id}: {it.Summary}");
            }

            if (g.AllGoalsMet) { Ok("\n所有目標達成，任務完成 ✔"); break; }

            var open = g.Open.ToList();
            if (open.Count == 0)
            {
                Warn("  planner 本輪沒產出任何 open 意圖、且目標未達成 → 探索停擺，結束輪巡。");
                break;
            }

            foreach (var intent in open)
            {
                Section($"第 {round} 輪 · WORKER 領取意圖 #{intent.Id}");
                Info($"  意圖：{intent.Summary}");
                intent.State = "running";
                try { await Worker(llm, g, intent); }
                catch (Exception ex) { Warn("  worker 失敗：" + ex.Message); }
                intent.State = "done";
            }
            // 迴圈回到頂部 → planner 帶著本輪新產生的事實重新判目標（= ARTEX 的 NotifyDone 喚醒）
        }

        // ── 收尾總覽 ──
        Section("結束 · 圖狀態總覽");
        foreach (var goal in g.Goals)
            Console.WriteLine($"  goal #{goal.Id} [{(goal.Met ? "MET" : "open")}] {goal.Text}");
        Console.WriteLine($"  意圖 {g.Intents.Count} 條 · 事實 {g.Facts.Count} 條 · 共 {round} 輪");
        if (!g.AllGoalsMet) Warn("  仍有目標未達成（達到輪數上限或探索停擺）。");
    }

    // 創 goal：一次 LLM 呼叫，把一句話拆成可驗收的獨立子目標（只保留 set_goals）
    static async Task<List<string>> Decompose(Llm llm, string goalText)
    {
        const string sys =
            "你是滲透測試目標分解器。從使用者輸入裡辨識出【最終要達成、可交付/可核驗的結果】，拆成相互獨立的子目標。" +
            "資訊蒐集、偵察、漏洞分析、攻擊步驟、結果驗證都【不是】目標，不要列。不要臆造使用者未提及的目標。" +
            "只輸出 JSON，格式：{\"goals\":[\"目標一\",\"目標二\"]}。所有文字一律使用繁體中文。";
        var raw = await llm.CompleteAsync(new[] { new Msg("system", sys), new Msg("user", "任務目標：\n" + goalText) });
        var outp = JsonSerializer.Deserialize<DecomposeOut>(Extract(raw), JParse) ?? new();
        return outp.goals.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s.Trim()).ToList();
    }

    // planner：讀圖態勢 → prove 已達成目標 + add_intent 補新方向（最多 4 條）
    static async Task<PlanOut> Planner(Llm llm, Graph g)
    {
        const string sys =
            "你是授權滲透測試系統的【規劃者】，被反覆喚醒。職責：讀態勢 → 判目標 → 只在確有未覆蓋的新方向時補充探索意圖。" +
            "你只規劃、不執行，本輪產物只能是【判定目標】或【生成意圖描述】，絕不自己動手。" +
            "判目標：某目標已被下方 recent_facts 裡的事實真正證明達成時，用 prove 標記（goal_id + reason）；沒證據就不要標。" +
            "補意圖：每條 intent 是一句話的探索方向（測試目標 + 做什麼 + 為什麼），與已有 open/running 意圖不可重複，最多 4 條。" +
            "硬底線：只要還有目標未達成、且當前沒有任何 open/running 意圖，本輪就【必須】至少產出一條意圖。" +
            "若所有已知方向都已被在跑意圖覆蓋、或目標已達成，intents 留空。" +
            "只輸出 JSON：{\"prove\":[{\"goal_id\":1,\"reason\":\"...\"}],\"intents\":[\"方向一\",\"方向二\"]}。所有文字一律使用繁體中文。";
        var user = "【本輪態勢（graph_overview）】：\n" + Snapshot(g) + "\n\n據此判定目標，並決定是否補方向。";
        var raw = await llm.CompleteAsync(new[] { new Msg("system", sys), new Msg("user", user) });
        return JsonSerializer.Deserialize<PlanOut>(Extract(raw), JParse) ?? new();
    }

    // worker：領一條意圖，用 shell 命令實際執行，把觀察寫回事實（小型 agent 迴圈）
    static async Task Worker(Llm llm, Graph g, Intent intent)
    {
        string sys =
            "你是授權滲透測試系統的【執行者】。你領到一條探索意圖，要用 shell 命令實際執行偵察/測試，把【觀察到的事實】寫回。" +
            "每一步只輸出一個 JSON，二選一：" +
            "①執行一條命令：{\"action\":\"bash\",\"cmd\":\"curl -s http://...\"}；" +
            "②結束並寫回：{\"action\":\"done\",\"facts\":[\"事實一\",\"事實二\"],\"finding\":null或\"漏洞摘要\",\"conclusion\":\"一句話結論\"}。" +
            $"最多 {MaxWorkerTurns} 步。命令要非互動、簡短、以唯讀偵察為主；拿到足夠觀察就盡快 done。所有文字一律使用繁體中文。";
        var msgs = new List<Msg>
        {
            new("system", sys),
            new("user", "探索意圖：\n" + intent.Summary + "\n\n開始執行。"),
        };

        for (int turn = 1; turn <= MaxWorkerTurns; turn++)
        {
            var raw = await llm.CompleteAsync(msgs);
            msgs.Add(new Msg("assistant", raw));

            WorkerStep step;
            try { step = JsonSerializer.Deserialize<WorkerStep>(Extract(raw), JParse) ?? new(); }
            catch { Warn("    （無法解析 worker 輸出，結束本意圖）"); return; }

            if (step.action == "bash" && !string.IsNullOrWhiteSpace(step.cmd))
            {
                Dim("    $ " + step.cmd);
                var outp = await RunShellAsync(step.cmd!);
                Dim("    " + Truncate(outp, 800).Replace("\n", "\n    "));
                msgs.Add(new Msg("user", "命令輸出（截斷）：\n" + Truncate(outp, 4000)));
                continue;
            }

            // action=done（或任何非 bash）→ 把事實寫回圖
            if (step.facts != null)
                foreach (var f in step.facts)
                    if (!string.IsNullOrWhiteSpace(f))
                    {
                        var fact = g.AddFact(f.Trim(), intent.Id);
                        Ok($"    fact #{fact.Id}: {fact.Summary}");
                    }
            if (!string.IsNullOrWhiteSpace(step.finding)) Warn($"    ⚠ finding: {step.finding}");
            if (!string.IsNullOrWhiteSpace(step.conclusion)) Info($"    結論: {step.conclusion}");
            return;
        }
        Warn($"    （達到 {MaxWorkerTurns} 步上限，視為 exhausted，收尾）");
    }

    // 把圖的現況序列化成 planner 要讀的態勢快照（對應 ARTEX 的 graph_overview）
    static string Snapshot(Graph g)
    {
        var snap = new
        {
            goals = g.Goals.Select(x => new { id = x.Id, text = x.Text, met = x.Met }),
            intents_open_running = g.Intents.Where(i => i.State != "done").Select(i => new { id = i.Id, summary = i.Summary, state = i.State }),
            recent_done = g.Intents.Where(i => i.State == "done").TakeLast(8).Select(i => new { id = i.Id, summary = i.Summary }),
            recent_facts = g.Facts.TakeLast(12).Select(f => new { id = f.Id, summary = f.Summary, from_intent = f.FromIntentId }),
        };
        return JsonSerializer.Serialize(snap, JPrint);
    }

    // ── 小工具 ──

    // 從模型回覆裡挖出 JSON 物件（容忍 ```json 圍欄與多餘前後文）
    static string Extract(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "{}";
        int a = s.IndexOf('{'), b = s.LastIndexOf('}');
        return (a >= 0 && b > a) ? s.Substring(a, b - a + 1) : s;
    }

    public static string Truncate(string s, int n) => string.IsNullOrEmpty(s) || s.Length <= n ? s : s[..n] + "…";

    static async Task<string> RunShellAsync(string cmd)
    {
        try
        {
            var psi = new ProcessStartInfo { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true };
            if (OperatingSystem.IsWindows()) { psi.FileName = "cmd.exe"; psi.ArgumentList.Add("/c"); psi.ArgumentList.Add(cmd); }
            else { psi.FileName = "/bin/bash"; psi.ArgumentList.Add("-c"); psi.ArgumentList.Add(cmd); }

            using var p = Process.Start(psi);
            if (p is null) return "(無法啟動行程)";
            var outT = p.StandardOutput.ReadToEndAsync();
            var errT = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(30_000)) { try { p.Kill(true); } catch { } return "(命令逾時 30s，已終止)"; }
            var o = await outT; var e = await errT;
            var res = o;
            if (!string.IsNullOrWhiteSpace(e)) res += "\n[stderr] " + e;
            return string.IsNullOrWhiteSpace(res) ? "(無輸出)" : res.Trim();
        }
        catch (Exception ex) { return "(命令執行失敗：" + ex.Message + ")"; }
    }

    // ── 彩色輸出 ──
    static void Section(string s) { Console.ForegroundColor = ConsoleColor.Cyan; Console.WriteLine("\n==== " + s + " ===="); Console.ResetColor(); }
    static void Ok(string s) { Console.ForegroundColor = ConsoleColor.Green; Console.WriteLine(s); Console.ResetColor(); }
    static void Info(string s) { Console.ForegroundColor = ConsoleColor.Yellow; Console.WriteLine(s); Console.ResetColor(); }
    static void Warn(string s) { Console.ForegroundColor = ConsoleColor.Red; Console.WriteLine(s); Console.ResetColor(); }
    static void Dim(string s) { Console.ForegroundColor = ConsoleColor.DarkGray; Console.WriteLine(s); Console.ResetColor(); }
}
