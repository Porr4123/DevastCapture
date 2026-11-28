# DevastCapture

Solução com dois projetos (.NET 8):

- **DevastCapture** – conecta ao Chrome via DevTools Protocol (porta 9222) e grava os frames WebSocket do devast.io em `.jsonl`.
  `dotnet run --project DevastCapture -- --launch`
  Também grava a **entrada física** (teclado e mouse) em `<arquivo>_input.jsonl`:
  `--mouse-hz 60` (1 a 240; sugerido 30 a 60) e `--no-input` para desligar.
  Não é um keylogger do sistema: roda só dentro da aba do jogo, grava o código da tecla (`KeyW`), não o caractere,
  e em campos de texto (chat) grava apenas `TYPING`. Mantenha a aba visível e em foco (o navegador reduz timers de abas em segundo plano).
- **DevastDecoder** – lê o `.jsonl` e gera o log *refinado* (CSVs decodificados + `summary.json` + `.zip`).
  `dotnet run --project DevastDecoder -- logs/devast_XXXX.jsonl`
  Opções: `--out pasta`, `--marker SYNC` (texto procurado no tráfego, para sincronizar com vídeo), `--no-zip`.

O zip gerado (`*_refined.zip`) é o que deve ser enviado para análise. Notas do protocolo: ver conversa / `PROTOCOL.md`.

Se existir `<arquivo>_input.jsonl` ao lado do `.jsonl`, o decodificador alinha a entrada com os frames no tempo e gera
`input_events.csv`, `input_mouse.csv` e, em `aligned.csv`, as colunas `mouse_x, mouse_y, mouse_nx, mouse_ny, keys_held`
(posição do mouse e teclas seguradas no instante de cada atualização do jogador).
