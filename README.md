# DevastCapture

Solução com dois projetos (.NET 8):

- **DevastCapture** – conecta ao Chrome via DevTools Protocol (porta 9222) e grava os frames WebSocket do devast.io em `.jsonl`.
  `dotnet run --project DevastCapture -- --launch`
- **DevastDecoder** – lê o `.jsonl` e gera o log *refinado* (CSVs decodificados + `summary.json` + `.zip`).
  `dotnet run --project DevastDecoder -- logs/devast_XXXX.jsonl`
  Opções: `--out pasta`, `--marker SYNC` (texto procurado no tráfego, para sincronizar com vídeo), `--no-zip`.

O zip gerado (`*_refined.zip`) é o que deve ser enviado para análise. Notas do protocolo: ver conversa / `PROTOCOL.md`.
