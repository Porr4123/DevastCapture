using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

// DevastDecoder - le um .jsonl gerado pelo DevastCapture e produz um log "refinado":
// CSVs ja decodificados + summary.json + (opcional) um .zip pronto para enviar.
// Analise offline: apenas le o arquivo, nao se conecta a nada.
//
// Uso:
//   dotnet run --project DevastDecoder -- [arquivo.jsonl] [--out pasta] [--marker SYNC] [--no-zip]
// Sem arquivo, usa o .jsonl mais recente de ./logs ou do diretorio atual.

// tipo 0x14: bytes apos o 1o sao XOR com uma chave que MUDA por sessao (0xCF, 0x8F...): detectada abaixo
const int RecordSize = 20;                   // registro de 20 bytes apos 1 byte de cabecalho
// id do jogador local: registro tipo A mais frequente (muda por sessao), detectado abaixo

// frames de saida de 6 bytes (47 5B 7D B9 <b4> C9): b4 -> direcao (observado vs deslocamento)
var dir6 = new Dictionary<byte, string>
{
    [0x6B] = "idle", [0x3B] = "up", [0x33] = "down", [0x69] = "left", [0x6F] = "right",
    [0x39] = "up-left", [0x31] = "down-left", [0x37] = "down-right", [0x35] = "up-right?",
};

string? input = null, outDir = null, marker = "SYNC";
bool zip = true;
for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--out": outDir = args[++i]; break;
        case "--marker": marker = args[++i]; break;
        case "--no-zip": zip = false; break;
        default: input ??= args[i]; break;
    }
}

if (input == null)
{
    input = new[] { "logs", "." }
        .Where(Directory.Exists)
        .SelectMany(d => Directory.GetFiles(d, "devast_*.jsonl"))
        .OrderByDescending(f => File.GetLastWriteTimeUtc(f))
        .FirstOrDefault();
}
if (input == null || !File.Exists(input))
{
    Console.WriteLine("Informe o arquivo .jsonl (ex.: dotnet run --project DevastDecoder -- logs/devast_XXXX.jsonl)");
    return 1;
}

string baseName = Path.GetFileNameWithoutExtension(input);
outDir ??= Path.Combine(Path.GetDirectoryName(Path.GetFullPath(input))!, baseName + "_refined");
Directory.CreateDirectory(outDir);
byte[] markerBytes = Encoding.ASCII.GetBytes(marker);

// pre-varredura 1: chave XOR = byte mais frequente do payload 0x14 (o texto claro e majoritariamente 0x00)
var freq = new long[256];
foreach (var line0 in File.ReadLines(input))
{
    if (string.IsNullOrWhiteSpace(line0)) continue;
    using var d0 = JsonDocument.Parse(line0);
    var r0 = d0.RootElement;
    if (r0.GetProperty("dir").GetString() != "in" || r0.GetProperty("opcode").GetInt32() != 2) continue;
    byte[] b0 = Convert.FromBase64String(r0.GetProperty("b64").GetString()!);
    if (b0.Length > 1 && b0[0] == 0x14) for (int i = 1; i < b0.Length; i++) freq[b0[i]]++;
}
byte xorKey = (byte)Array.IndexOf(freq, freq.Max());

// pre-varredura 2: id do jogador = registro tipo A (byte 3 == 0) mais frequente
var idCount = new Dictionary<int, long>();
foreach (var line1 in File.ReadLines(input))
{
    if (string.IsNullOrWhiteSpace(line1)) continue;
    using var d1 = JsonDocument.Parse(line1);
    var r1 = d1.RootElement;
    if (r1.GetProperty("dir").GetString() != "in" || r1.GetProperty("opcode").GetInt32() != 2) continue;
    byte[] b1 = Convert.FromBase64String(r1.GetProperty("b64").GetString()!);
    if (b1.Length < 22 || b1[0] != 0x14) continue;
    // frame: [0]=tipo, [1]=cabecalho, registros de 20 bytes a partir do indice 2
    for (int o = 2; o + RecordSize <= b1.Length; o += RecordSize)
    {
        byte k0 = (byte)(b1[o] ^ xorKey), k1 = (byte)(b1[o + 1] ^ xorKey), k3 = (byte)(b1[o + 3] ^ xorKey);
        if (k3 == 0) { int id = k0 | (k1 << 8); idCount[id] = idCount.GetValueOrDefault(id) + 1; }
    }
}
int playerKey = idCount.Count == 0 ? -1 : idCount.OrderByDescending(kv => kv.Value).First().Key;
byte pid0 = (byte)(playerKey & 0xFF), pid1 = (byte)((playerKey >> 8) & 0xFF);
Console.WriteLine($"Chave XOR detectada: 0x{xorKey:X2} | id do jogador: " + (playerKey < 0 ? "?" : $"0x{playerKey:X4}"));

StreamWriter Open(string name) => new(Path.Combine(outDir, name), false, new UTF8Encoding(false));
static string Q(string s) => "\"" + s.Replace("\"", "\"\"") + "\"";

using var wRec = Open("in_0x14_records.csv");
using var wOther = Open("in_other.csv");
using var wText = Open("in_text.csv");
using var wOut = Open("out_frames.csv");
using var wTrack = Open("player_track.csv");
using var wAligned = Open("aligned.csv");
using var wMarkers = Open("markers.csv");

wRec.WriteLine("t_ms,frame,rec,kind_b3,id_u16_b0,id_u16_b6,b2,b4,b5,x1,y1,x2,y2,tail,raw_hex");
wOther.WriteLine("t_ms,type,len,hex");
wText.WriteLine("t_ms,text");
wOut.WriteLine("t_ms,len,dir6,hex");
wTrack.WriteLine("t_ms,x,y,x2,y2,b2");
wAligned.WriteLine("t_ms,x,y,x2,y2,angle_b2,last_out_dir,last_out_hex,ms_since_out");
wMarkers.WriteLine("t_ms,dir,opcode,len,xor_key,offset,hex");

long frames = 0, firstT = long.MaxValue, lastT = 0, in14 = 0, records = 0;
var countIn = new SortedDictionary<int, long>();
var countOutLen = new SortedDictionary<int, long>();
var countDir = new SortedDictionary<string, long>();
long markerHits = 0;
double dist = 0; long prevT = 0; int prevX = 0, prevY = 0; bool havePrev = false; long jumps = 0;
string lastOutDir = ""; string lastOutHex = ""; long lastOutT = 0;

foreach (var line in File.ReadLines(input))
{
    if (string.IsNullOrWhiteSpace(line)) continue;
    using var doc = JsonDocument.Parse(line);
    var root = doc.RootElement;
    long t = root.GetProperty("t_ms").GetInt64();
    string dir = root.GetProperty("dir").GetString()!;
    int opcode = root.GetProperty("opcode").GetInt32();
    byte[] raw = opcode == 2
        ? Convert.FromBase64String(root.GetProperty("b64").GetString()!)
        : Encoding.UTF8.GetBytes(root.GetProperty("text").GetString()!);
    frames++;
    firstT = Math.Min(firstT, t);
    lastT = Math.Max(lastT, t);

    // marcador de sincronizacao (texto simples ou XOR de 1 byte)
    if (raw.Length >= markerBytes.Length)
    {
        for (int key = 0; key < 256; key++)
        {
            if (key != 0 && !(dir == "out" || (dir == "in" && raw[0] == 0x14))) continue;
            int off = IndexOfXor(raw, markerBytes, (byte)key);
            if (off >= 0)
            {
                markerHits++;
                wMarkers.WriteLine($"{t},{dir},{opcode},{raw.Length},{key},{off},{Convert.ToHexString(raw)}");
            }
        }
    }

    if (dir == "in" && opcode == 1)
    {
        wText.WriteLine($"{t},{Q(Encoding.UTF8.GetString(raw))}");
    }
    else if (dir == "in" && raw.Length > 0 && raw[0] == 0x14)
    {
        in14++;
        byte[] d = new byte[raw.Length - 1];
        for (int i = 0; i < d.Length; i++) d[i] = (byte)(raw[i + 1] ^ xorKey);
        int n = d.Length >= 1 ? (d.Length - 1) / RecordSize : 0;
        for (int r = 0; r < n; r++)
        {
            var k = new ReadOnlySpan<byte>(d, 1 + r * RecordSize, RecordSize);
            ushort x1 = BinaryPrimitives.ReadUInt16LittleEndian(k.Slice(8, 2));
            ushort y1 = BinaryPrimitives.ReadUInt16LittleEndian(k.Slice(10, 2));
            ushort x2 = BinaryPrimitives.ReadUInt16LittleEndian(k.Slice(12, 2));
            ushort y2 = BinaryPrimitives.ReadUInt16LittleEndian(k.Slice(14, 2));
            records++;
            wRec.WriteLine(string.Join(",",
                t, in14, r, k[3],
                Convert.ToHexString(k.Slice(0, 2)), Convert.ToHexString(k.Slice(6, 2)),
                k[2], k[4], k[5], x1, y1, x2, y2,
                Convert.ToHexString(k.Slice(16, 4)), Convert.ToHexString(k)));

            if (playerKey >= 0 && k[3] == 0 && k[0] == pid0 && k[1] == pid1)
            {
                wTrack.WriteLine($"{t},{x1},{y1},{x2},{y2},{k[2]}");
                wAligned.WriteLine($"{t},{x1},{y1},{x2},{y2},{k[2]},{lastOutDir},{lastOutHex},{(lastOutT == 0 ? -1 : t - lastOutT)}");
                if (havePrev)
                {
                    double dd = Math.Sqrt(Math.Pow(x1 - prevX, 2) + Math.Pow(y1 - prevY, 2));
                    if (dd > 400) jumps++; else dist += dd;
                }
                prevX = x1; prevY = y1; prevT = t; havePrev = true;
            }
        }
    }
    else if (dir == "in")
    {
        int type = raw.Length > 0 ? raw[0] : -1;
        countIn[type] = countIn.GetValueOrDefault(type) + 1;
        wOther.WriteLine($"{t},{type},{raw.Length},{Convert.ToHexString(raw)}");
    }
    else
    {
        string dr = raw.Length == 6 ? dir6.GetValueOrDefault(raw[4], "?") : "";
        countOutLen[raw.Length] = countOutLen.GetValueOrDefault(raw.Length) + 1;
        if (dr != "") countDir[dr] = countDir.GetValueOrDefault(dr) + 1;
        wOut.WriteLine($"{t},{raw.Length},{dr},{Convert.ToHexString(raw)}");
        lastOutHex = Convert.ToHexString(raw);
        lastOutDir = dr != "" ? dr : "len" + raw.Length;
        lastOutT = t;
    }
}

// fecha os arquivos antes do zip (no Windows um arquivo aberto para escrita nao pode ser lido)
foreach (var w in new[] { wRec, wOther, wText, wOut, wTrack, wAligned, wMarkers }) w.Dispose();

var summary = new Dictionary<string, object?>
{
    ["source"] = Path.GetFileName(input),
    ["xor_key"] = "0x" + xorKey.ToString("X2"),
    ["player_id"] = playerKey < 0 ? null : "0x" + playerKey.ToString("X4"),
    ["frames_total"] = frames,
    ["duration_s"] = frames == 0 ? 0 : (lastT - firstT) / 1000.0,
    ["in_0x14_frames"] = in14,
    ["in_0x14_records"] = records,
    ["in_other_by_type"] = countIn.ToDictionary(kv => "0x" + kv.Key.ToString("X2"), kv => kv.Value),
    ["out_by_length"] = countOutLen.ToDictionary(kv => kv.Key.ToString(), kv => kv.Value),
    ["out_dir6"] = countDir,
    ["player_distance_units"] = Math.Round(dist),
    ["player_position_jumps_gt_400"] = jumps,
    ["marker"] = marker,
    ["marker_hits"] = markerHits,
};
File.WriteAllText(Path.Combine(outDir, "summary.json"),
    JsonSerializer.Serialize(summary, new JsonSerializerOptions { WriteIndented = true }));

Console.WriteLine($"Refinado em: {outDir}");
Console.WriteLine($"{frames} frames | {in14} frames 0x14 | {records} registros | marcadores: {markerHits}");

if (zip)
{
    string zipPath = outDir.TrimEnd(Path.DirectorySeparatorChar) + ".zip";
    if (File.Exists(zipPath)) File.Delete(zipPath);
    ZipFile.CreateFromDirectory(outDir, zipPath, CompressionLevel.Optimal, false);
    Console.WriteLine($"Zip para enviar: {zipPath}");
}
return 0;

static int IndexOfXor(byte[] data, byte[] pat, byte key)
{
    for (int i = 0; i + pat.Length <= data.Length; i++)
    {
        int j = 0;
        while (j < pat.Length && (byte)(data[i + j] ^ key) == pat[j]) j++;
        if (j == pat.Length) return i;
    }
    return -1;
}
