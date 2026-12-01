# DevastCapture

Solução com três projetos (.NET 8):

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

## DevastReplay – gravação depurável

Abre o jogo num Chrome próprio e grava **tudo que a página faz** (WebSocket, timers, listeners, storage, fetch/XHR, WebAssembly,
erros, console, todo JS executado inclusive `eval`) com pilha de chamadas. Dois modos:

- **observe** (padrão): só observa o jogo normal.
  `dotnet run --project DevastReplay`
- **replay**: troca o WebSocket por um servidor **falso** que reproduz os frames gravados (`--replay log.jsonl`) com o tempo original.
  Nada é enviado ao servidor do jogo; o que o cliente "enviaria" vai para `out.jsonl` (mesmo formato do DevastCapture, o DevastDecoder lê).
  `dotnet run --project DevastReplay -- --replay logs/devast_X.jsonl --from 600 --to 660 --speed 1 --paused`
  - Entrada injetada (eventos DOM sintéticos, só em replay): `--input log_input.jsonl` ou `--keys "KeyW@1000-6000,KeyD@8000-9000"`.
  - `--offline-after 8000` corta a rede do navegador 8 s após o load (cliente realmente isolado).
  - Console: `p` pausa, `r` retoma, `s [n]` avança n frames, `x 0.25` velocidade, `m texto` marcador, `q` sai. A página também tem um HUD com os mesmos controles.
  - Outras opções: `--no-scripts`, `--profile` (perfil de CPU), `--canvas` (conta chamadas do canvas), `--seed N` (Math.random determinístico), `--no-hud`, `--url`, `--port`, `--chrome`, `--out`.

Saída em `replay_AAAAMMDD_HHMMSS/`: `trace.jsonl`, `out.jsonl`, `scripts/` (+ `scripts.jsonl`), `profile.cpuprofile`, `session.json`.
Abra `DevastReplay/replay-viewer.html` no navegador e carregue o `trace.jsonl` (linha do tempo, filtros, busca, pilha de chamadas, setas para navegar).
