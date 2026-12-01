using System.Diagnostics;
using System.Globalization;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// DevastReplay - "gravacao depuravel" de uma execucao do jogo no Chrome.
//
// Dois modos:
//   observe (padrao): abre o jogo normalmente e grava tudo o que a pagina faz (so observa).
//   replay  (--replay log.jsonl): troca o WebSocket por um servidor FALSO que reproduz os frames gravados.
//           Nada e enviado ao servidor do jogo. O que o cliente "enviaria" e gravado em out.jsonl.
//
// Saida (pasta --out, padrao replay_AAAAMMDD_HHMMSS):
//   trace.jsonl     eventos da pagina com horario (WebSocket, timers, listeners, storage, rede, erros, console...)
//   out.jsonl       frames que o cliente enviou, no mesmo formato do DevastCapture (o DevastDecoder le)
//   scripts/        TODO codigo JS executado, inclusive eval/new Function (via Debugger.scriptParsed)
//   scripts.jsonl   indice dos scripts
//   profile.cpuprofile  (--profile) abre em DevTools > Desempenho/JavaScript Profiler
//   session.json    configuracao e totais
//
// Opcoes:
//   --replay log.jsonl  --from 0  --to 600   trecho em segundos desde o 1o frame de entrada do log
//   --speed 1  --paused                      velocidade e inicio pausado
//   --input x_input.jsonl | --keys "KeyW@1000-6000,KeyD@8000-9000"   entrada injetada (SO com --replay)
//   --offline-after 8000                     corta a rede do navegador N ms apos o load (SO com --replay)
//   --url https://devast.io  --port 9223  --chrome caminho  --out pasta
//   --no-scripts  --profile  --canvas  --seed 123  --no-hud
// Comandos no console durante a execucao: p (pausa)  r (retoma)  s [n] (avanca n frames)  x <v> (velocidade)
//   m <texto> (marcador)  i (status)  q (sair)

CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;

string Arg(string name, string def)
{
    int i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
}
bool Has(string name) => args.Contains(name);

string? replayLog = Has("--replay") ? Arg("--replay", "") : null;
bool replayMode = !string.IsNullOrEmpty(replayLog);
double fromS = double.Parse(Arg("--from", "0"));
double toS = double.Parse(Arg("--to", "1e9"));
double speed = double.Parse(Arg("--speed", "1"));
bool startPaused = Has("--paused");
string? inputFile = Has("--input") ? Arg("--input", "") : null;
string? keysSpec = Has("--keys") ? Arg("--keys", "") : null;
int offlineAfter = int.Parse(Arg("--offline-after", "0"));
string startUrl = Arg("--url", "https://devast.io");
int port = int.Parse(Arg("--port", "9223"));
string outDir = Arg("--out", $"replay_{DateTime.Now:yyyyMMdd_HHmmss}");
bool noScripts = Has("--no-scripts");
bool profile = Has("--profile");
string? seedArg = Has("--seed") ? Arg("--seed", "") : null;

// Trava de seguranca: entrada injetada e corte de rede so existem junto do servidor FALSO.
if (!replayMode && (inputFile != null || keysSpec != null || offlineAfter > 0))
{
    Console.WriteLine("--input, --keys e --offline-after so valem com --replay (cliente isolado). O modo observe nunca injeta nada na conexao real.");
    return 1;
}
if (replayMode && !File.Exists(replayLog))
{
    Console.WriteLine($"Log nao encontrado: {replayLog}");
    return 1;
}

var frames = new List<ReplayFrame>();
string? wsPath = null;
double firstEpoch = 0;
var inputs = new List<JsonObject>();
if (replayMode)
{
    (frames, wsPath, firstEpoch) = LoadFrames(replayLog!, fromS, toS);
    if (frames.Count == 0) { Console.WriteLine("Nenhum frame de entrada no trecho pedido."); return 1; }
    double span = frames[^1].Rel;
    Console.WriteLine($"Replay: {frames.Count} frames de entrada, {span / 1000:F1} s de gravacao (caminho do socket: {wsPath})");
    if (inputFile != null) inputs.AddRange(LoadRecordedInput(inputFile, firstEpoch, span));
    if (keysSpec != null) inputs.AddRange(ParseKeys(keysSpec));
    if (inputs.Count > 0) Console.WriteLine($"Entrada a injetar: {inputs.Count} eventos (eventos DOM sinteticos dentro da pagina)");
}

Directory.CreateDirectory(Path.Combine(outDir, "scripts"));
var traceW = new StreamWriter(Path.Combine(outDir, "trace.jsonl"), false, new UTF8Encoding(false)) { AutoFlush = true };
var outW = new StreamWriter(Path.Combine(outDir, "out.jsonl"), false, new UTF8Encoding(false)) { AutoFlush = true };
var scriptsW = new StreamWriter(Path.Combine(outDir, "scripts.jsonl"), false, new UTF8Encoding(false)) { AutoFlush = true };
object traceLock = new();
long traceCount = 0, outCount = 0, outSkipped = 0, scriptCount = 0, scriptFiles = 0;
long startEpochMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
var scriptByHash = new Dictionary<string, string>();

void Trace(JsonObject o)
{
    lock (traceLock) { traceW.WriteLine(o.ToJsonString()); traceCount++; }
}
double NowEpoch() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

LaunchBrowser(port, Arg("--chrome", ""));

var cdp = new Cdp();
try
{
    // 1) esperar o alvo (pagina) do Chrome recem aberto
    using var http = new HttpClient();
    string? pageWs = null;
    for (int attempt = 0; attempt < 60 && pageWs == null; attempt++)
    {
        try
        {
            var json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", cts.Token);
            foreach (var t in JsonNode.Parse(json)!.AsArray())
                if ((string?)t?["type"] == "page") { pageWs = (string?)t?["webSocketDebuggerUrl"]; break; }
        }
        catch (HttpRequestException) { }
        if (pageWs == null) await Task.Delay(500, cts.Token);
    }
    if (pageWs == null) { Console.WriteLine("Chrome nao respondeu na porta " + port); return 1; }
    await cdp.ConnectAsync(pageWs, cts.Token);

    // 2) configuracao do agente
    var cfg = new JsonObject
    {
        ["mode"] = replayMode ? "replay" : "observe",
        ["speed"] = speed,
        ["paused"] = startPaused,
        ["hud"] = !Has("--no-hud"),
        ["canvas"] = Has("--canvas"),
    };
    if (seedArg != null) cfg["seed"] = long.Parse(seedArg);
    if (wsPath != null) cfg["wsPath"] = wsPath;
    string agentJs = LoadAgent().Replace("__CFG__", cfg.ToJsonString());

    // 3) instalar tudo ANTES de navegar, para o agente existir desde o primeiro script da pagina
    await cdp.SendAsync("Page.enable");
    await cdp.SendAsync("Runtime.enable");
    await cdp.SendAsync("Runtime.addBinding", new JsonObject { ["name"] = "__devastTrace" });
    if (offlineAfter > 0) await cdp.SendAsync("Network.enable");
    if (!noScripts)
    {
        await cdp.SendAsync("Debugger.enable");
        // 'debugger;' no codigo da pagina nao deve parar a execucao (equivale a "desativar pontos de interrupcao")
        await cdp.SendAsync("Debugger.setSkipAllPauses", new JsonObject { ["skip"] = true });
    }
    if (profile)
    {
        await cdp.SendAsync("Profiler.enable");
        await cdp.SendAsync("Profiler.setSamplingInterval", new JsonObject { ["interval"] = 200 });
        await cdp.SendAsync("Profiler.start");
    }
    await cdp.SendAsync("Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = agentJs });
    await cdp.SendAsync("Page.navigate", new JsonObject { ["url"] = startUrl });

    Console.WriteLine($"Gravando em {Path.GetFullPath(outDir)} ({(replayMode ? "replay" : "observe")}). Comandos: p r s x m i q. Ctrl+C para encerrar.");
    if (replayMode)
        Console.WriteLine("Mantenha a aba visivel e em foco: o navegador reduz os timers de abas em segundo plano.");

    // comandos digitados no console
    _ = Task.Run(async () =>
    {
        string? line;
        while (!cts.IsCancellationRequested && (line = Console.ReadLine()) != null)
        {
            try { await HandleCommand(line.Trim()); } catch (Exception) { /* conexao encerrada */ }
        }
    });

    // 4) laco de eventos
    while (!cts.IsCancellationRequested && cdp.IsOpen)
    {
        var msg = await cdp.ReceiveAsync(cts.Token);
        if (msg == null) break;
        var method = (string?)msg["method"];
        var p = msg["params"];
        if (method == null || p == null) continue;

        switch (method)
        {
            case "Runtime.bindingCalled":
                if ((string?)p["name"] == "__devastTrace") await OnAgentBatch((string?)p["payload"]);
                break;

            case "Runtime.consoleAPICalled":
                {
                    var parts = new List<string>();
                    if (p["args"] is JsonArray cargs)
                        foreach (var a in cargs)
                            parts.Add(a?["value"]?.ToJsonString() ?? (string?)a?["description"] ?? (string?)a?["type"] ?? "?");
                    Trace(new JsonObject { ["k"] = "console", ["t"] = (double?)p["timestamp"] ?? NowEpoch(), ["level"] = (string?)p["type"], ["text"] = string.Join(" ", parts) });
                    break;
                }

            case "Runtime.exceptionThrown":
                {
                    var d = p["exceptionDetails"];
                    Trace(new JsonObject
                    {
                        ["k"] = "exception", ["t"] = (double?)p["timestamp"] ?? NowEpoch(),
                        ["text"] = (string?)d?["exception"]?["description"] ?? (string?)d?["text"],
                        ["url"] = (string?)d?["url"], ["line"] = (int?)d?["lineNumber"], ["col"] = (int?)d?["columnNumber"],
                    });
                    break;
                }

            case "Debugger.scriptParsed":
                OnScriptParsed(p);
                break;

            case "Debugger.paused":
                await cdp.SendAsync("Debugger.resume");
                break;

            case "Page.loadEventFired":
                if (offlineAfter > 0)
                {
                    _ = Task.Run(async () =>
                    {
                        await Task.Delay(offlineAfter);
                        await cdp.SendAsync("Network.emulateNetworkConditions", new JsonObject
                        {
                            ["offline"] = true, ["latency"] = 0, ["downloadThroughput"] = -1, ["uploadThroughput"] = -1,
                        });
                        Trace(new JsonObject { ["k"] = "host.offline", ["t"] = NowEpoch() });
                        Console.WriteLine("[rede do navegador cortada]");
                    });
                }
                break;
        }
    }
}
catch (OperationCanceledException) { }
catch (WebSocketException) { Console.WriteLine("\nNavegador fechado."); }

// 5) encerramento: perfil de CPU, se pedido
if (profile && cdp.IsOpen)
{
    try
    {
        var tcs = new TaskCompletionSource<JsonNode?>();
        await cdp.SendAsync("Profiler.stop", null, m => tcs.TrySetResult(m));
        using var cts2 = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        while (!tcs.Task.IsCompleted && cdp.IsOpen)
        {
            var m = await cdp.ReceiveAsync(cts2.Token);
            if (m == null) break;
        }
        var prof = tcs.Task.IsCompleted ? tcs.Task.Result?["result"]?["profile"] : null;
        if (prof != null) File.WriteAllText(Path.Combine(outDir, "profile.cpuprofile"), prof.ToJsonString());
    }
    catch (Exception) { /* sem perfil */ }
}

lock (traceLock) { traceW.Dispose(); }
outW.Dispose();
scriptsW.Dispose();
File.WriteAllText(Path.Combine(outDir, "session.json"), new JsonObject
{
    ["mode"] = replayMode ? "replay" : "observe",
    ["start_epoch_ms"] = startEpochMs,
    ["args"] = new JsonArray(args.Select(a => (JsonNode?)JsonValue.Create(a)).ToArray()),
    ["replay_frames"] = frames.Count,
    ["trace_events"] = traceCount,
    ["client_frames_out"] = outCount,
    ["client_frames_out_skipped"] = outSkipped,
    ["scripts_parsed"] = scriptCount,
    ["script_files"] = scriptFiles,
}.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
Console.WriteLine($"\nFim. {traceCount} eventos, {outCount} frames enviados pelo cliente, {scriptFiles} scripts salvos -> {Path.GetFullPath(outDir)}");
return 0;

// ===================== funcoes locais =====================

async Task Eval(string expression)
{
    await cdp.SendAsync("Runtime.evaluate", new JsonObject { ["expression"] = expression });
}

async Task OnAgentBatch(string? payload)
{
    JsonNode? root;
    try { root = JsonNode.Parse(payload ?? "null"); } catch (JsonException) { return; }   // vem da pagina: nao e confiavel
    if (root?["ev"] is not JsonArray evs) return;
    foreach (var node in evs)
    {
        if (node is not JsonObject ev) continue;
        string kind = (string?)ev["k"] ?? "";
        Trace(ev);
        switch (kind)
        {
            case "agent.ready":
                Console.WriteLine($"[pagina pronta] {(string?)ev["url"]}");
                if (replayMode) await PushReplayAsync();
                break;
            case "ws.send":
                WriteClientFrame(ev);
                break;
            case "ws.new":
                Console.WriteLine($"[ws {((int?)ev["fake"] == 1 ? "FALSO" : "real")}] {(string?)ev["url"]}");
                break;
            case "replay.go":
            case "replay.pause":
            case "replay.resume":
            case "replay.step":
            case "replay.speed":
            case "replay.end":
            case "mark":
                Console.WriteLine($"[{kind}] {ev["pos"]?.ToJsonString() ?? (string?)ev["label"]}");
                break;
        }
    }
}

// frame enviado pelo cliente -> out.jsonl no formato do DevastCapture (o DevastDecoder le)
void WriteClientFrame(JsonObject ev)
{
    int op = (int?)ev["op"] ?? 0;
    string? b64 = (string?)ev["b64"], text = (string?)ev["text"];
    if ((op == 2 && b64 == null) || (op == 1 && text == null) || op == 0) { outSkipped++; return; }
    double t = (double?)ev["t"] ?? NowEpoch();
    var o = new JsonObject
    {
        ["n"] = ++outCount,
        ["t_ms"] = (long)(t - startEpochMs),
        ["utc"] = DateTimeOffset.FromUnixTimeMilliseconds((long)t).UtcDateTime.ToString("O"),
        ["cdp_ts"] = 0,
        ["dir"] = "out",
        ["ws"] = (int?)ev["fake"] == 1 ? "replay" : "real",
        ["opcode"] = op,
        ["len"] = (int?)ev["len"] ?? 0,
    };
    if (op == 2) o["b64"] = b64; else o["text"] = text;
    outW.WriteLine(o.ToJsonString());
    string hex = (string?)ev["hex"] ?? text ?? "";
    Console.WriteLine($"  -> {(int?)ev["len"],5} B  {hex[..Math.Min(hex.Length, 24)]}");
}

async Task PushReplayAsync()
{
    for (int i = 0; i < frames.Count; i += 300)
    {
        var arr = new JsonArray();
        for (int j = i; j < Math.Min(i + 300, frames.Count); j++)
        {
            var f = frames[j];
            arr.Add(new JsonArray(f.Rel, f.Op, f.Payload, f.N));
        }
        await Eval($"window.__devastReplayPush({arr.ToJsonString()})");
    }
    for (int i = 0; i < inputs.Count; i += 500)
    {
        var arr = new JsonArray();
        for (int j = i; j < Math.Min(i + 500, inputs.Count); j++) arr.Add(inputs[j].DeepClone());
        await Eval($"window.__devastReplayPushInput({arr.ToJsonString()})");
    }
    await Eval("window.__devastReplayGo()");
}

void OnScriptParsed(JsonNode p)
{
    scriptCount++;
    if (scriptCount > 20000) return;                                   // protecao contra enxurrada de eval
    string scriptId = (string?)p["scriptId"] ?? "";
    string url = (string?)p["url"] ?? "";
    string hash = (string?)p["hash"] ?? "";
    double t = NowEpoch();
    if (hash != "" && scriptByHash.TryGetValue(hash, out var known))
    {
        scriptsW.WriteLine(new JsonObject { ["t"] = t, ["scriptId"] = scriptId, ["url"] = url, ["hash"] = hash, ["file"] = known, ["dup"] = true }.ToJsonString());
        return;
    }
    _ = cdp.SendAsync("Debugger.getScriptSource", new JsonObject { ["scriptId"] = scriptId }, resp =>
    {
        string? src = (string?)resp?["result"]?["scriptSource"];
        if (src == null || src.StartsWith("/*devast-agent*/")) return;  // nosso proprio agente nao entra
        if (url == "" && (src.StartsWith("window.__devast") || src.StartsWith("JSON.stringify(window.__devast"))) return;  // comandos do host (Runtime.evaluate)
        string fileName = $"{++scriptFiles:00000}_{(hash.Length >= 8 ? hash[..8] : "nohash")}.js";
        File.WriteAllText(Path.Combine(outDir, "scripts", fileName), src);
        if (hash != "") scriptByHash[hash] = fileName;
        scriptsW.WriteLine(new JsonObject
        {
            ["t"] = t, ["scriptId"] = scriptId, ["url"] = url, ["hash"] = hash, ["file"] = fileName, ["length"] = src.Length,
            ["kind"] = url == "" ? "eval/inline" : "arquivo",
        }.ToJsonString());
        Trace(new JsonObject { ["k"] = "script", ["t"] = t, ["file"] = fileName, ["url"] = url, ["length"] = src.Length });
    });
}

async Task HandleCommand(string line)
{
    if (line == "") return;
    var parts = line.Split(' ', 2, StringSplitOptions.TrimEntries);
    switch (parts[0])
    {
        case "p": await Eval("window.__devastCtl.pause()"); break;
        case "r": await Eval("window.__devastCtl.resume()"); break;
        case "s": await Eval($"window.__devastCtl.step({(parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 1)})"); break;
        case "x":
            if (parts.Length > 1 && double.TryParse(parts[1], out var v)) await Eval($"window.__devastCtl.speed({v})");
            break;
        case "m": await Eval($"window.__devastCtl.mark({JsonValue.Create(parts.Length > 1 ? parts[1] : "marca")!.ToJsonString()})"); break;
        case "i": await Eval("JSON.stringify(window.__devastCtl.status())"); Console.WriteLine("(status no trace: p/r/s geram eventos replay.*)"); break;
        case "q": cts.Cancel(); break;
        default: Console.WriteLine("Comandos: p r s [n] x <v> m <texto> i q"); break;
    }
}

static string LoadAgent()
{
    var asm = Assembly.GetExecutingAssembly();
    string name = asm.GetManifestResourceNames().First(n => n.EndsWith("replay-agent.js", StringComparison.Ordinal));
    using var s = asm.GetManifestResourceStream(name)!;
    using var r = new StreamReader(s, Encoding.UTF8);
    return r.ReadToEnd();
}

static double EpochMs(string utc)
{
    var d = DateTime.Parse(utc, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind).ToUniversalTime();
    return (d.Ticks - DateTime.UnixEpoch.Ticks) / 10000.0;
}

static (List<ReplayFrame>, string?, double) LoadFrames(string path, double fromSec, double toSec)
{
    var list = new List<ReplayFrame>();
    string? sockPath = null;
    long tBase = -1, tSel = -1;
    double epochSel = 0;
    foreach (var ln in File.ReadLines(path))
    {
        if (string.IsNullOrWhiteSpace(ln)) continue;
        using var doc = JsonDocument.Parse(ln);
        var r = doc.RootElement;
        if (r.GetProperty("dir").GetString() != "in") continue;
        long t = r.GetProperty("t_ms").GetInt64();
        if (tBase < 0)
        {
            tBase = t;
            try { sockPath = new Uri(r.GetProperty("ws").GetString()!).AbsolutePath; } catch (UriFormatException) { }
        }
        double relAbs = t - tBase;
        if (relAbs < fromSec * 1000) continue;
        if (relAbs > toSec * 1000) break;
        if (tSel < 0) { tSel = t; epochSel = EpochMs(r.GetProperty("utc").GetString()!); }
        int op = r.GetProperty("opcode").GetInt32();
        string payload = op == 2 ? r.GetProperty("b64").GetString()! : r.GetProperty("text").GetString()!;
        list.Add(new ReplayFrame(t - tSel, op, payload, r.GetProperty("n").GetInt64()));
    }
    return (list, sockPath, epochSel);
}

// entrada gravada pelo DevastCapture (<log>_input.jsonl): tempo de epoch da pagina -> tempo relativo ao 1o frame reproduzido
static List<JsonObject> LoadRecordedInput(string path, double epochSel, double spanMs)
{
    var res = new List<JsonObject>();
    foreach (var ln in File.ReadLines(path))
    {
        if (string.IsNullOrWhiteSpace(ln)) continue;
        JsonNode? node;
        try { node = JsonNode.Parse(ln); } catch (JsonException) { continue; }
        if (node?["p"] is not JsonObject pl) continue;
        int w = (int?)(double?)pl["w"] ?? 0, h = (int?)(double?)pl["h"] ?? 0;
        if (pl["ev"] is not JsonArray evs) continue;
        foreach (var e in evs)
        {
            if (e is not JsonObject eo) continue;
            double rel = ((double?)eo["t"] ?? 0) - epochSel;
            if (rel < -50 || rel > spanMs + 1000) continue;
            string k = (string?)eo["k"] ?? "";
            if (k is not ("m" or "kd" or "ku" or "md" or "mu" or "wh")) continue;
            var o = new JsonObject { ["r"] = rel, ["k"] = k, ["w"] = w, ["h"] = h };
            foreach (var f in new[] { "c", "b", "x", "y", "dx", "dy", "m" })
                if (eo[f] != null) o[f] = eo[f]!.DeepClone();
            res.Add(o);
        }
    }
    return res;
}

// "KeyW@1000-6000,KeyD@8000-9000": tecla segurada de t0 a t1 (ms de replay)
static List<JsonObject> ParseKeys(string spec)
{
    var res = new List<JsonObject>();
    foreach (var part in spec.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
    {
        var at = part.Split('@');
        if (at.Length != 2) continue;
        var rng = at[1].Split('-');
        if (rng.Length != 2) continue;
        if (!double.TryParse(rng[0], out var t0) || !double.TryParse(rng[1], out var t1)) continue;
        res.Add(new JsonObject { ["r"] = t0, ["k"] = "kd", ["c"] = at[0], ["m"] = 0 });
        res.Add(new JsonObject { ["r"] = t1, ["k"] = "ku", ["c"] = at[0], ["m"] = 0 });
    }
    return res;
}

static void LaunchBrowser(int debugPort, string custom)
{
    var pf = Environment.GetEnvironmentVariable("ProgramFiles") ?? "";
    var pf86 = Environment.GetEnvironmentVariable("ProgramFiles(x86)") ?? "";
    var local = Environment.GetEnvironmentVariable("LOCALAPPDATA") ?? "";
    var candidates = new[]
    {
        custom,
        Path.Combine(pf, @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(pf86, @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(local, @"Google\Chrome\Application\chrome.exe"),
        Path.Combine(pf86, @"Microsoft\Edge\Application\msedge.exe"),
        "/Applications/Google Chrome.app/Contents/MacOS/Google Chrome",
        "/usr/bin/google-chrome",
        "/usr/bin/chromium",
    };
    var exe = candidates.FirstOrDefault(c => !string.IsNullOrWhiteSpace(c) && File.Exists(c));
    if (exe == null) { Console.WriteLine("Chrome/Edge nao encontrado. Use --chrome \"caminho\"."); return; }
    var profileDir = Path.Combine(Path.GetTempPath(), "devast-replay-profile");
    Process.Start(new ProcessStartInfo(exe,
        $"--remote-debugging-port={debugPort} --user-data-dir=\"{profileDir}\" --no-first-run about:blank")
    { UseShellExecute = false });
}

// ===================== tipos =====================

record ReplayFrame(double Rel, int Op, string Payload, long N);

class Cdp : IDisposable
{
    readonly ClientWebSocket ws = new();
    readonly SemaphoreSlim sendLock = new(1, 1);          // ClientWebSocket aceita 1 envio por vez
    readonly Dictionary<int, Action<JsonNode?>> callbacks = new();
    readonly byte[] rbuf = new byte[64 * 1024];
    int nextId = 0;

    public bool IsOpen => ws.State == WebSocketState.Open;

    public Task ConnectAsync(string url, CancellationToken ct) => ws.ConnectAsync(new Uri(url), ct);

    public async Task<int> SendAsync(string method, JsonObject? prm = null, Action<JsonNode?>? cb = null)
    {
        int id = Interlocked.Increment(ref nextId);
        if (cb != null) lock (callbacks) callbacks[id] = cb;
        var cmd = new JsonObject { ["id"] = id, ["method"] = method };
        if (prm != null) cmd["params"] = prm;
        var bytes = Encoding.UTF8.GetBytes(cmd.ToJsonString());
        await sendLock.WaitAsync();
        try { await ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None); }
        finally { sendLock.Release(); }
        return id;
    }

    // Le uma mensagem completa. Respostas a comandos acionam o callback do comando e tambem sao devolvidas (sem "method").
    public async Task<JsonNode?> ReceiveAsync(CancellationToken ct)
    {
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(rbuf, ct);
            if (res.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(rbuf, 0, res.Count);
        } while (!res.EndOfMessage);

        var msg = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()));
        if (msg?["id"] != null && msg["method"] == null)
        {
            int id = (int)msg["id"]!;
            Action<JsonNode?>? cb = null;
            lock (callbacks) { if (callbacks.TryGetValue(id, out cb)) callbacks.Remove(id); }
            cb?.Invoke(msg);
        }
        return msg;
    }

    public void Dispose() => ws.Dispose();
}
