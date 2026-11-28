using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;

// DevastCapture - grava os frames WebSocket (entrada/saída) de uma aba do navegador
// usando o Chrome DevTools Protocol. Passivo: só observa o que o seu navegador já envia/recebe.
//
// Uso:
//   dotnet run -- --launch                 (abre o Chrome com depuração e carrega devast.io)
//   dotnet run -- --reload                 (anexa a um Chrome já aberto com --remote-debugging-port=9222)
// Opções: --port 9222  --filter devast.io  --out arquivo.jsonl  --chrome "caminho\chrome.exe"
//
// Gravação de entrada (teclado + mouse), ligada por padrão, SOMENTE dentro da aba do jogo:
//   --mouse-hz 60   taxa de amostragem do mouse (1 a 240; sugerido 30 a 60)
//   --no-input      desliga a gravação de entrada
// Não é um keylogger do sistema: roda como script na página do jogo (via DevTools), só vê eventos dessa aba,
// grava o CÓDIGO da tecla (KeyW, Space...) e não o caractere; em campos de texto (chat) grava apenas "TYPING".
// Saída: <arquivo>_input.jsonl, com horário de época (ms) do mesmo relógio do campo "utc" dos frames.

string Arg(string name, string def)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : def;
}

int port = int.Parse(Arg("--port", "9222"));
string filter = Arg("--filter", "devast.io");
string outFile = Arg("--out", $"devast_{DateTime.Now:yyyyMMdd_HHmmss}.jsonl");
bool launch = args.Contains("--launch");
bool reload = launch || args.Contains("--reload");
int mouseHz = Math.Clamp(int.Parse(Arg("--mouse-hz", "60")), 1, 240);
bool recordInput = !args.Contains("--no-input");
string inputFile = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(outFile))!,
    Path.GetFileNameWithoutExtension(outFile) + "_input.jsonl");

// Script injetado na aba do jogo (ver DevastCapture/input-recorder.js para o mesmo código comentado)
string recorderJs = """
(() => {
  if (window.__devastRec) return;
  window.__devastRec = true;
  const HZ = __HZ__;                       // amostragem do mouse (Hz)
  const send = (o) => { try { window.__devastInput(JSON.stringify(o)); } catch (e) {} };
  const now = () => performance.timeOrigin + performance.now();   // epoch ms (relogio da mesma maquina do capturador)
  const editable = (t) => !!t && (t.isContentEditable || /^(INPUT|TEXTAREA|SELECT)$/.test(t.tagName || ''));
  const mods = (e) => (e.shiftKey ? 1 : 0) | (e.ctrlKey ? 2 : 0) | (e.altKey ? 4 : 0) | (e.metaKey ? 8 : 0);
  let buf = [];
  let mx = null, my = null, mdx = 0, mdy = 0;

  // Teclado: grava o CODIGO da tecla (KeyW, Space...), nunca o caractere. Em campos de texto (ex.: chat) grava so "TYPING".
  addEventListener('keydown', (e) => { if (e.repeat) return; buf.push({ k: 'kd', t: now(), c: editable(e.target) ? 'TYPING' : e.code, m: mods(e) }); }, true);
  addEventListener('keyup', (e) => { buf.push({ k: 'ku', t: now(), c: editable(e.target) ? 'TYPING' : e.code, m: mods(e) }); }, true);

  // Mouse: posicao mais recente + movimento acumulado, amostrados em taxa fixa
  addEventListener('mousemove', (e) => { mx = e.clientX; my = e.clientY; mdx += e.movementX || 0; mdy += e.movementY || 0; }, true);
  addEventListener('mousedown', (e) => { mx = e.clientX; my = e.clientY; buf.push({ k: 'md', t: now(), b: e.button, x: e.clientX, y: e.clientY }); }, true);
  addEventListener('mouseup', (e) => { buf.push({ k: 'mu', t: now(), b: e.button, x: e.clientX, y: e.clientY }); }, true);
  addEventListener('wheel', (e) => { buf.push({ k: 'wh', t: now(), dy: e.deltaY }); }, { capture: true, passive: true });
  addEventListener('blur', () => { buf.push({ k: 'blur', t: now() }); });
  addEventListener('focus', () => { buf.push({ k: 'focus', t: now() }); });

  setInterval(() => {
    if (mx === null) return;
    buf.push({ k: 'm', t: now(), x: mx, y: my, dx: mdx, dy: mdy });
    mdx = 0; mdy = 0;
  }, 1000 / HZ);

  // Envia em lotes (4x por segundo) com o tamanho da janela, para normalizar a posicao do mouse depois
  setInterval(() => {
    if (!buf.length) return;
    const ev = buf; buf = [];
    send({ w: innerWidth, h: innerHeight, dpr: devicePixelRatio, ev });
  }, 250);
})();
""".Replace("__HZ__", mouseHz.ToString());

using var cts = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

if (launch) LaunchBrowser(port, Arg("--chrome", ""), filter);

var sw = Stopwatch.StartNew();
int cmdId = 0;
long count = 0, bytesIn = 0, bytesOut = 0, framesIn = 0, framesOut = 0;
var urls = new Dictionary<string, string>();
using var writer = new StreamWriter(outFile, append: false, new UTF8Encoding(false)) { AutoFlush = true };
using var inputWriter = recordInput
    ? new StreamWriter(inputFile, append: false, new UTF8Encoding(false)) { AutoFlush = true }
    : null;
long inputBatches = 0, inputEvents = 0;

try
{
    // 1) Descobrir a aba do jogo
    using var http = new HttpClient();
    string? wsUrl = null;
    while (wsUrl == null)
    {
        try
        {
            var json = await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", cts.Token);
            foreach (var t in JsonNode.Parse(json)!.AsArray())
            {
                var url = (string?)t?["url"] ?? "";
                if ((string?)t?["type"] == "page" && url.Contains(filter, StringComparison.OrdinalIgnoreCase))
                {
                    wsUrl = (string?)t?["webSocketDebuggerUrl"];
                    break;
                }
            }
        }
        catch (HttpRequestException) { }

        if (wsUrl == null)
        {
            Console.WriteLine($"Aguardando aba com '{filter}' na porta {port}...");
            await Task.Delay(1500, cts.Token);
        }
    }

    // 2) Conectar ao CDP e ligar a captura de rede
    using var ws = new ClientWebSocket();
    await ws.ConnectAsync(new Uri(wsUrl), cts.Token);
    await SendCmd(ws, 1, "Network.enable");
    // Também captura WebSockets abertos em iframes e workers (alvos filhos da aba).
    await SendCmd(ws, 4, "Target.setAutoAttach", new JsonObject
    {
        ["autoAttach"] = true, ["waitForDebuggerOnStart"] = false, ["flatten"] = true
    });
    if (recordInput) await InstallInput(ws, 10, recorderJs, null);
    if (reload)
    {
        // WebSockets abertos antes de anexar não são vistos; recarregar garante captura desde o início.
        await SendCmd(ws, 2, "Page.enable");
        await SendCmd(ws, 3, "Page.reload");
    }
    Console.WriteLine($"Capturando -> {Path.GetFullPath(outFile)}  (Ctrl+C para parar)");
    if (recordInput)
        Console.WriteLine($"Entrada (teclado: códigos de tecla; mouse a {mouseHz} Hz) -> {inputFile}\n"
            + "Mantenha a aba do jogo visível e em foco: o navegador reduz os timers de abas em segundo plano.");
    Console.WriteLine();

    // 3) Loop de eventos
    var buf = new byte[64 * 1024];
    while (!cts.IsCancellationRequested && ws.State == WebSocketState.Open)
    {
        using var ms = new MemoryStream();
        WebSocketReceiveResult res;
        do
        {
            res = await ws.ReceiveAsync(buf, cts.Token);
            if (res.MessageType == WebSocketMessageType.Close) goto done;
            ms.Write(buf, 0, res.Count);
        } while (!res.EndOfMessage);

        var msg = JsonNode.Parse(Encoding.UTF8.GetString(ms.ToArray()));
        var method = (string?)msg?["method"];
        var p = msg?["params"];
        if (method == null || p == null) continue;

        switch (method)
        {
            case "Target.attachedToTarget":
                {
                    var sid = (string?)p["sessionId"];
                    var info = p["targetInfo"];
                    Console.WriteLine($"[alvo anexado] {(string?)info?["type"]} {(string?)info?["url"]}");
                    if (sid != null)
                    {
                        await SendCmd(ws, ++cmdId + 100, "Network.enable", null, sid);
                        await SendCmd(ws, ++cmdId + 100, "Target.setAutoAttach", new JsonObject
                        {
                            ["autoAttach"] = true, ["waitForDebuggerOnStart"] = false, ["flatten"] = true
                        }, sid);
                        var ttype = (string?)info?["type"];
                        if (recordInput && (ttype == "iframe" || ttype == "page"))
                            await InstallInput(ws, 1000 + 4 * (++cmdId), recorderJs, sid);
                        await SendCmd(ws, ++cmdId + 100, "Runtime.runIfWaitingForDebugger", null, sid);
                    }
                    break;
                }
            case "Runtime.bindingCalled":
                if ((string?)p["name"] == "__devastInput" && inputWriter != null)
                {
                    try
                    {
                        // reserializa: o payload vem da página, então não é copiado cru para o arquivo
                        var pj = JsonNode.Parse((string?)p["payload"] ?? "null");
                        var line = new JsonObject
                        {
                            ["recv_utc"] = DateTime.UtcNow.ToString("O"),
                            ["t_ms"] = sw.ElapsedMilliseconds,
                            ["p"] = pj,
                        };
                        inputWriter.WriteLine(line.ToJsonString());
                        inputBatches++;
                        inputEvents += (pj?["ev"] as JsonArray)?.Count ?? 0;
                    }
                    catch (Exception) { /* payload invalido vindo da pagina: ignora */ }
                }
                break;
            case "Network.webSocketCreated":
                urls[(string)p["requestId"]!] = (string)p["url"]!;
                Console.WriteLine($"[ws aberto] {(string)p["url"]!}");
                break;
            case "Network.webSocketFrameSent":
                Record("out", p);
                break;
            case "Network.webSocketFrameReceived":
                Record("in", p);
                break;
            case "Network.webSocketClosed":
                Console.WriteLine($"[ws fechado] {(urls.TryGetValue((string)p["requestId"]!, out var u) ? u : "?")}");
                break;
        }
    }
done:;
}
catch (OperationCanceledException) { }
catch (WebSocketException) { Console.WriteLine("\nNavegador fechado."); }

if (count == 0)
    Console.WriteLine("\nNenhum frame capturado. Veja se apareceu '[ws aberto]' durante o jogo; se não, o jogo não usa WebSocket nesta aba.");
Console.WriteLine($"\nResumo: {count} frames | entrada {framesIn} ({bytesIn} B) | saída {framesOut} ({bytesOut} B) | {sw.Elapsed:mm\\:ss}");
Console.WriteLine($"Arquivo: {Path.GetFullPath(outFile)}");
if (recordInput) Console.WriteLine($"Entrada: {inputEvents} eventos em {inputBatches} lotes -> {inputFile}");

void Record(string dir, JsonNode p)
{
    var r = p["response"]!;
    int op = (int)r["opcode"]!;
    string data = (string?)r["payloadData"] ?? "";
    byte[] raw = op == 2 ? Convert.FromBase64String(data) : Encoding.UTF8.GetBytes(data);
    var rid = (string)p["requestId"]!;

    var o = new JsonObject
    {
        ["n"] = ++count,
        ["t_ms"] = sw.ElapsedMilliseconds,
        ["utc"] = DateTime.UtcNow.ToString("O"),
        ["cdp_ts"] = (double)p["timestamp"]!,
        ["dir"] = dir,
        ["ws"] = urls.TryGetValue(rid, out var url) ? url : rid,
        ["opcode"] = op,
        ["len"] = raw.Length,
    };
    if (op == 2)
    {
        o["b64"] = data;
        o["hex_head"] = Convert.ToHexString(raw, 0, Math.Min(raw.Length, 32));
    }
    else o["text"] = data;
    writer.WriteLine(o.ToJsonString());

    if (dir == "in") { framesIn++; bytesIn += raw.Length; } else { framesOut++; bytesOut += raw.Length; }
    string preview = op == 2 ? Convert.ToHexString(raw, 0, Math.Min(raw.Length, 24)) : data[..Math.Min(data.Length, 60)];
    Console.WriteLine($"{sw.ElapsedMilliseconds,8} ms {(dir == "in" ? "<-" : "->")} {raw.Length,6} B  {preview}");
}

static async Task InstallInput(ClientWebSocket ws, int idBase, string js, string? sid)
{
    await SendCmd(ws, idBase, "Runtime.enable", null, sid);
    await SendCmd(ws, idBase + 1, "Runtime.addBinding", new JsonObject { ["name"] = "__devastInput" }, sid);
    await SendCmd(ws, idBase + 2, "Page.addScriptToEvaluateOnNewDocument", new JsonObject { ["source"] = js }, sid);
    await SendCmd(ws, idBase + 3, "Runtime.evaluate", new JsonObject { ["expression"] = js }, sid);
}

static Task SendCmd(ClientWebSocket ws, int id, string method, JsonObject? prm = null, string? sessionId = null)
{
    var cmd = new JsonObject { ["id"] = id, ["method"] = method };
    if (prm != null) cmd["params"] = prm;
    if (sessionId != null) cmd["sessionId"] = sessionId;
    var bytes = Encoding.UTF8.GetBytes(cmd.ToJsonString());
    return ws.SendAsync(bytes, WebSocketMessageType.Text, true, CancellationToken.None);
}

static void LaunchBrowser(int port, string custom, string site)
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
    if (exe == null)
    {
        Console.WriteLine("Chrome/Edge não encontrado. Use --chrome \"caminho\".");
        return;
    }
    var profile = Path.Combine(Path.GetTempPath(), "devast-capture-profile");
    Process.Start(new ProcessStartInfo(exe,
        $"--remote-debugging-port={port} --user-data-dir=\"{profile}\" https://{site}")
    { UseShellExecute = false });
}
