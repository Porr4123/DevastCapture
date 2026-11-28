# Protocolo devast.io - notas de engenharia reversa (captura 20261128_000134)

Fonte: 22.594 frames, 1 WebSocket. Legenda: [OK] confirmado nos dados; [HIP] hipotese.

## Entrada (servidor -> cliente), binario
- [OK] Byte 0 = tipo. Tipo 0x14 (72%) = atualizacao do mundo, ~16 Hz (62 ms).
- [OK] Tipo 0x14: bytes 1.. XOR com chave **que muda por sessao** (0xCF na sessao 1, 0x8F na sessao 2). Deteccao: byte mais frequente do payload (o claro e majoritariamente 0x00). O id do jogador tambem muda (0x0B16 -> 0x9804); e o registro tipo A mais frequente. Saida (47 5B...) NAO muda entre sessoes. Decodificado = 1 byte de cabecalho (quase sempre 0) + N registros de 20 bytes.
  (len-1) % 20 == 0 em 11.579/11.579 frames.
- Registro (20 bytes, indices apos decodificar):
  - [OK] 8..9 x (u16 LE), 10..11 y (u16 LE); 12..15 segundo par (x2,y2). x2,y2 == x,y em 65% dos registros. Faixa: x 0..4550, y 0..14350.
  - [OK] byte 3: 0 => registro tipo A (entidade); !=0 => tipo B (objeto, categorias 1,3,4,6,9,0x0b,0x0d...). Em A, bytes 6..7 = 0000; em B, bytes 6..7 = id u16 sequencial.
  - [HIP] tipo A: bytes 0..1 = id da entidade (0x0B16 = jogador local, 7.819 registros).
  - [HIP] byte 2 = angulo/rotacao (0..255) da entidade.
  - bytes 4,5 e 16..19 = flags/estado (nao decodificados).
- Frames de ~500-2500 B: snapshots (muitos registros tipo B em grade de 100 unidades).
- Tipos curtos (1-10 B), texto claro (sem XOR): 0x0E, 0x2B, 0x10, 0x07, 0x35, 0x3A, 0x41... [nao decodificados]
- Texto (opcode 1): JSON, ex. [1,12,24222,"nome",0,0] (entrada de jogador), listas de nomes.

## Saida (cliente -> servidor), binario, ~4 Hz
- [OK] Sempre comeca com 47 5B; tamanho 4..18. Ultimo byte fixo por tamanho (6->C9, 7->95, 8->79).
- [OK] Frames de 6 bytes `47 5B 7D B9 <b4> C9`: b4 = direcao de movimento (correlacao com deslocamento do jogador, ~40 un/250 ms):
  6B idle | 3B cima | 33 baixo | 69 esquerda | 6F direita | 39 cima-esq | 31 baixo-esq | 37 baixo-dir | 35 cima-dir [HIP]
  Aditivo: (b4 ^ 6B): esq=02, dir=04, cima=50, baixo=58.
- [HIP] Frames de 7/8 bytes: carregam direcao + 2 bytes variaveis (provavel mira/mouse). Nao decodificado.
- [HIP] Frames de 12 bytes (69x): acao pontual.

## Proximo passo
Capturas controladas (parado; so uma direcao; so mouse em circulos; atacar; abrir inventario)
para fechar bytes 4,5,16..19 e frames de 7/8/12 bytes.
