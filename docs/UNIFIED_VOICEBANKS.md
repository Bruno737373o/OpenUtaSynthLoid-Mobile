# OpenUtaSynthLoid Mobile 2.0.3.0

## Versão unificada 2.0.3.0

- Integra as melhorias de carregamento e pronúncia com a implementação OpenV6 e OpenV7 do AntiGravity.
- Importação de bancos `.tar.gz` e `.tgz` em fluxo, com suporte a metadados PAX e identificação de manifestos Freeloid V4.
- Os arquivos são extraídos em uma área temporária, com proteção contra caminhos externos e links dentro do arquivo.

## Síntese nativa VOCALOID6 (OpenV6), VOCALOID7 (OpenV7 / Freeloid MIT), pronúncia EN/PT-BR/JA e otimizações (2.0.28)

### 1. VOCALOID6 comercial nativo (`libvocaloid6.so` — OpenV6 + `V6Speakers.json`)
- O motor `libvocaloid6.so` agora detecta e abre diretamente bancos comerciais VOCALOID6 com modelos reais `VTBR` (`ver == 6`, >= 144 bytes) + `.vpit` + `.vtmg` (sem exigir `v6.yaml`), mantendo a rejeição estrita (`RequiresVocaloidRuntime = true`) para contêineres vazios, corrompidos ou incompatíveis.
- Adicionada a tabela completa `V6Speakers.json`, seleção de múltiplos modelos/estilos via expressão `vm01`/`vm02` (`score["speaker"]`), fallback de condição de timing para modelos `.vtmg` por voz (`timing_model->conditions() < 8`), mapeamento cross-lingual PT/ES/KO e suporte a `cl`/`br`/`Asp`/`4`/`?`/`@l`.
- **Validado com `MikuV6.zip` real**: `HATSUNE_MIKU_V6_ORIGINAL` e `HATSUNE_MIKU_V6_SOFT` abrem como `mode="openv6_native"` e sintetizam nativamente em **japonês, inglês e português brasileiro** com 0 amostras NaN/Inf e periodicidade de pitch **0,987–0,997** em 44,1 kHz.

### 2. VOCALOID7 nativo em Rust puro sem dependências (`libvocaloid7.so` — OpenV7 / Freeloid MIT)
- Integrada biblioteca estática Rust MIT (`native/vocaloid/openv7_rs`, baseada no projeto [Freeloid](https://www.freeloid.com/) / `irratium/freeloid`, licença em `assets/licenses/Freeloid.MIT.txt`) compilada sem dependências externas (`std::thread::scope` no lugar de `rayon`) e vinculada estaticamente em `libvocaloid7.so` para `arm64-v8a` e `x86_64` (alinhamento ELF `0x4000` / 16 KB).
- Suporta bancos VOCALOID7 com `.vmanifest` + `.vtb2` (`VTBR` `ver == 16`) + `.vpit` (`VPIT` `ver == 16`) + `.vtmg` (local ou compartilhado `Singers/models/vocaloid7/VOCALOID7.vtmg`) e pacotes Freeloid (`.tar.xz`/`.txz`/`.7z`/`voicebank.json`).
- **Investigação dos instaladores (`V4-Editor.rar` e `VOCALOID7_Editor_Installer_x64.exe`)**:
  - `V4-Editor.rar`: contém instalador Inno Setup (`vocaloid4_4.3.0_setup.exe`) e DLLs Windows ReWire/VST, sem bancos de voz.
  - `VOCALOID7_Editor_Installer_x64.exe`: empacotador Flexera `ISSetupStream` v4 no overlay PE `0x135400` (11 streams ofuscados com seed `[0x13, 0x35, 0x86, 0x07]`, reset a cada 1024 bytes + zlib) contendo `VOCALOID7 Editor.msi` → `Data1.cab` com binários Windows x64, `VOCALOID7.vtmg` (`ver == 3`, 148,9 KB) e o banco VOCALOID7 AI **`asa`** (`BXHPECHANDRW3XEL.vmanifest`, `asa.vtb2` `ver == 16`, `asa.vpit` `ver == 16`, estilos `Normal`, `Power` e `Soft`).
  - **Validado com o banco real `asa` V7** (extraído apenas em diretório temporário durante os testes, sem modificar `Downloads`): `Normal`, `Power` e `Soft` abrem em `mode="openv7_native"` e sintetizam JA, EN e PT-BR com 0 NaN/Inf (periodicidade até **0,997** em `Soft`). Sem `VOCALOID7.vtmg`, o banco continua reportando `RequiresVocaloidRuntime = true` sem síntese artificial.

### 3. Correções de pronúncia (Inglês em Vocaloids, Português Brasileiro e Japonês)
- **Inglês (Vocaloid 4/6/7)**: `VocaloidPhonemizer` agora carrega o CMUdict preservando os dígitos de tonicidade (`0`/`1`/`2`) de `g2p_arpabet`, distinguindo schwa átono (`AH0 → @`, ex.: *about*, *banana*, *support*, *the*) de vogal tônica (`AH1/2 → V`, ex.: *love*, *cup*); expandiu coalescência rótica (`Q@`, `O@`, `e@`, `I@`, `U@`, `@r`), contrações (`don't`, `won't`, `I'm`, `you're`, `they're`, `*’s` com sonoridade) e palavras hifenizadas (`star-light`). No `libvocaloid4.so` (`DaisyDatabase`), fonemas ingleses são expandidos para o inventário PHDC japonês (`mikuv4p.zip`) com tempos de ditongo (72%/28% + `ART`) e durações por classe consonantal.
- **Português Brasileiro (SynthV)**: `SynthVPhonemizer` corrigiu `x` sensível ao contexto (*exame* → `z`, *táxi* → `k s`, *próximo*/*texto* → `s`, *xícara* → `S`), dígrafos `sc`/`sç`/`xc` antes de `e`/`i` (*nascer*, *exceção* → `s` único), `gu`/`qu` (*água* → `g w a`, *guerra* → `g e`, *tranquilo* → `k w`), `z` final → `s` (*luz*, *feliz*), terminações nasais (`-am` átono → `an w` em *cantam*, `-em`/`-ens`/`-ém`/`-éns` → `en y (s)`, `-õem` → `on y`, *muito* → `m un y t u`), `r` forte pós-consonantal (*honra* → `x`), redução e palatalização de plurais (`-tes`/`-des`/`-es`/`-os`: *noites* → `n o i tS i s`, *cidades* → `s i d a dZ i s`, *flores* → `f l o r i s`, *olhos* → `o lh u s`) e redução por palavra em letras multipalavra (*de amor* → `dZ i a m o r`).
- **Japonês**: geminação romaji (`kk`/`tt`/`pp`/`ss`/`tch` → `cl`), empréstimos katakana (`ティ`/`ディ`/`ファ`/`シェ`/`ジェ`/`チェ`/`ツァ`/`ウィ`/`ヴァ`) e assimilação contextual de `ん` (`m` antes de `p/b/m`, `N` antes de `k/g`, `n` antes de `t/d/n`).

### 4. Otimizações de desempenho, memória e CPU
- **Vocaloid 4 (`DaisyDatabase`)**: descritor POSIX `pread` persistente (elimina `open`/`close` por unidade), cache PCM FIFO de 256 entradas protegido por mutex, mediana de 3 frames em `FRM2` e buffers `thread_local` no mixer TD-PSOLA.
- **Serialização de partitura e curvas**: `VocaloidRenderer.BuildScoreJson` e `SynthVRenderer.BuildRenderRequest` migrados para `JsonTextWriter` em streaming com pré-cálculo único de `int[] frameIndices` (eliminando consultas repetidas a `MsPosToTickPos` e alocações `JValue` por frame em `RynthVNative.BuildEnvelope` e `SynthVRenderer.BuildControls`).
- **Descoberta de cantores**: `SingerDiscoveryService` executa os 4 carregadores nativos (`Classic`, `Vogen`, `SynthV`, `Vocaloid`) em paralelo via `Task.WhenAll`, preservando ordem determinística; `VocaloidBankReader.ReadVocaloid7Metadata` reutiliza `ScanIndex`.

### 5. Validação completa (v2.0.28)
- **87/87 testes automatizados aprovados** (`OpenUtau.Unified.Tests` + 4/4 CTest nativos), cobrindo individualmente todos os bancos em `Downloads`: `MikuV6.zip` (`ORIGINAL` + `SOFT`), `mikuv4p.zip` (JA/EN/PT), `asa` V7 (`Normal`/`Power`/`Soft`), `Camila` e `Thiago` (PT-BR), `Kasane Teto AI 2`, `GUMI AI 2`, `Yi Xi 2`, `Kasane Teto (Lite)` e todos os **94 bancos Flat 1.4**.
- **APK exclusivo ARM64 (`arm64-v8a`) para Android 17 (API 37) com páginas de 16 KB**: `Version=2.0.28`, `BuildNumber=20028`, todas as bibliotecas nativas (`libvocaloid4.so`, `libvocaloid6.so`, `libvocaloid7.so`, `librynthvx.so`, `libopensv_native.so`, `libonnxruntime.so`, `libworldline.so`, etc.) alinhadas em `0x4000`, `zipalign -c -P 16 4` e `apksigner` verificados.

## OpenV6 experimental para bancos personalizados TrainV6 (2.0.23)

O `libvocaloid6.so` inclui o código MIT do OpenV6 do OpenUTAU++ (`ba5aa837551f8b7a61a8f7059e4f1cff9bca19d9`). A seleção só é realizada para pacotes personalizados identificados por `v6.yaml` e `bank.json`, com `NPIdx` explícito (byte inferior = linha de timbre, byte superior = linha de pitch). O aplicativo não usa o algoritmo de seleção por aproximação do C API original, nem a tabela de speakers vazia. A inferência recebe a nota e os fonemas, a curva de pitch e breathiness, e mantém 44,1 kHz com o pré-roll de 0,5 s ajustado à timeline do editor. A rota permanece experimental até a verificação com um banco real.

Importe o ZIP contendo o diretório completo, por exemplo:

```text
CustomVoice/
  v6.yaml             # format_version: 1, bank_id, language_id, model_directory: Model
  bank.json           # Components\\<bank_id>: TModelName, PModelName, NPIdx
  Model/
    voice.vtb2        # TModelName
    pitch.vpit        # PModelName
    voice.vtmg        # TModelName (ou VOCALOID6.vtmg original fornecido com o banco)
```

Imagens e modelos originais permanecem locais. A importação distingue essa estrutura dos bancos V7, mesmo que ambos usem `.vtb2`, verifica os arquivos registrados e mostra diagnóstico na ficha do cantor para pacotes incompletos. Os caminhos de modelos devem estar dentro do banco importado. Se o motor rejeitar os modelos, o render retorna silêncio com erro no log.

O teste real condicional `TrainV6_RealCustomPackage_RendersOriginalModel_WhenProvided` usa a variável `OPENUTAU_TRAINV6_TEST_BANK` com o caminho de um banco personalizado legítimo contendo os modelos originais completos. A pasta Downloads não continha um pacote desse formato. Os bancos comerciais criptografados V6/V7 continuam fora dessa rota, e o OpenV7 upstream ainda está incompleto (mesmo na tag anterior `v0.2.0`).

Validação Linux: 75 testes contabilizados pela suíte .NET, incluindo o teste real condicional que não executou por falta de banco; 4/4 testes CTest passaram, incluindo cinco casos de rejeição de pacotes TrainV6 inválidos e caminhos externos. A seleção nativa valida o índice explícito de duração; se o modelo original tiver uma única condição e o registro não especificar índice, usa essa condição única.

APK universal 2.0.23 (`BuildNumber=20023`, target API 37): verificação de `zipalign -c -P 16 4`, assinaturas APK v2/v3, licença OpenV6 em `assets/licenses/` e segmentos ELF LOAD de 40 bibliotecas (20 por ABI) com alinhamento mínimo `0x4000`. A versão final de `libvocaloid6.so` empacotada foi conferida nas duas ABIs. Nenhum dispositivo/emulador Android estava conectado via ADB.

## Compatibilidade com pacotes OpenUTAU++ (2.0.22)

Referência: [OpenUTAU++](https://github.com/aish22811-art/OpenUTAU-Plus-Plus), revisão `ba5aa83` (v0.3.0.0). A importação direta de `.vmanifest` e `.vtb2` agora preserva os modelos locais de timbre (`.vtb2`), pitch (`.vpit`) e duração (`.vtmg`) indicados por `NModelName`, `PModelName` e `TModelName`, além dos arquivos com o mesmo nome base. A seleção de `.vtb2` também preserva sua `.vmanifest` correspondente, quando disponível.

Para bancos com modelos compartilhados ou arquivos armazenados em diretórios diferentes, importe o ZIP contendo a estrutura completa `VoiceBank/` e `Model/`. O OpenUTAU++ usa um host Windows para bancos V3/V4/V5 instalados no VOCALOID e oferece um motor experimental OpenV6 para bancos personalizados TrainV6. A compilação experimental de `openv6_native.so` a partir da revisão citada foi bem-sucedida com NDK r30 para `arm64-v8a` e `x86_64`, com todos os segmentos ELF LOAD alinhados a `0x4000`. A biblioteca experimental ainda não integra o APK: não havia bancos TrainV6 de teste nos arquivos locais, e a seleção do speaker e a síntese precisam de validação real com seus modelos originais. Os bancos sem suporte de inferência continuam silenciosos.

A suíte unificada passou de 70 para 72 testes aprovados, incluindo os dois casos de importação direta e preservação dos modelos associados. Nenhum dispositivo Android estava conectado via ADB durante a validação. A suíte CTest do OpenV6 em Linux teve 3 testes aprovados, 7 ignorados por falta de dados externos e 1 falha (`test_speakers`, segfault após detectar tabela de speakers vazia em `V6Speakers.json`).

O OpenV7 dessa revisão não pôde ser configurado pelo CMake: faltam o diretório `tests/`, os cabeçalhos e vários arquivos C++ listados pelo próprio `CMakeLists.txt`.

O APK universal `2.0.22` (BuildNumber `20022`, target API 37) foi validado com assinatura v2/v3, `zipalign -c -P 16 4` e alinhamento ELF LOAD mínimo `0x4000` nas 40 bibliotecas nativas (20 por ABI). Todos os motores anteriormente distribuídos estão presentes no pacote.

Este aplicativo unifica `OpenUtaSynthLoid-Mobile`, `OpenSV-Flat` (OpenSV+ C ABI v3), `RynthVX` (Android ABI v3 com suporte nativo a SynthV 2 DNNI v3 + SynthV 1 AI Lite), `Vocaloid 4/6/7` (clean-room DSE/Daisy DDB/DDI com TD-PSOLA + WAV aberto), `UTAU` e `DiffSinger` (ONNX Runtime) em um único APK universal Android (`arm64-v8a` e `x86_64`, alinhado para páginas de 16 KB no Android 17 / API 37).

## Matriz de motores e formatos

| Motor | Formatos de importação | Instalação no app | Engine nativo (`arm64-v8a` + `x86_64`) | Estado real validado (2.0.21) |
|---|---|---|---|---|
| **SynthV 2 (SV2 DNNI v3)** | `.svpk2`, `.svpk`, pastas/ZIPs versionados (`201/`, `205/`), `configs.txt`/`meta.json`, `.dnni` | `builtin:synthv-pkg` / `builtin:synthv` | `librynthvx.so` (RynthVX ABI v3) | **Sintetiza nativamente**: `Kasane Teto AI 2` (rev 201/205), `GUMI AI 2` (rev 201/205) e `Yi Xi 2` (rev 201/205) validados com `modelos de duração.zip`, modos vocais, `pitchDelta`, expressões, predição de pitch e exportação WAV. |
| **SynthV Flat (1.4)** | `.sfpk` (`.dnni` + `opensv-voice.json`), `.zip` | `builtin:synthv-pkg` / `builtin:synthv` | `libopensv_native.so` (OpenSV+ C ABI v3) | **94 de 94 bancos (100%) prontos com os vocoders originais** ao importar `Flat1.4_Databases_Latest_260710.zip` + `vocoder.zip` (`0` vocoders faltantes, `0` substituições artificiais, `0` pastas GUID, `0` cantores fantasmas `Refresh`). Síntese nativa verificada em todos os grupos de vocoder (incluindo `ANRI Arcane`, `GUMI AI`, `Kasane Teto`, `Ritchy`, `POPY AI`, `AVER AI 2`, `Muxin AI 2`, `miki AI 2`). |
| **SynthV 1 AI Lite** | `.svpk`, `voice.nofs` (NOFS v10 `.type="mu"`, `gen2`+`dds`, sem vocoder neural) | `builtin:synthv-pkg` / `builtin:synthv` | `librynthvx.so` (RynthVX ABI v3 + LLSM `p3`) | **Sintetiza nativamente (NOVO em 2.0.21)**: `Kasane Teto (Lite)` (`teto-lite-installer.svpk`) detectada como `SynthV1Lite` e sintetizada nativamente em 48 kHz com duração `gen2` (`_pdcnv2`/`_durfv1`), F0 DDS v0 (`_ddfgv0`/`_f0dsv0`/`_ff0pv1`), timbre DDS, vocoder paramétrico LLSM `p3` e predição de pitch (`LoadRenderedPitch`). |
| **SynthV 1 (SV1 / Standard)** | `.svpk`, `voice.nofs` (NOFS v10), `clf-data`, `f0.dnni` | `builtin:synthv-pkg` / `builtin:synthv` | `libopensv_native.so` (SV1 AI) / `librynthvx.so` (`rvx_render_r2_std_json`) | Importação SV1 AI e R2Std (`sv1-std`) suportada com `clf-data` + `f0.dnni` compartilhados. |
| **Vocaloid 4 (V4)** | `.ddb` + `.ddi` (Daisy), WAV aberto, `voice.xml`, `v4voice.json`, `.zip/.rar/.uar` | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid4.so` (C ABI v1 + motor clean-room Daisy TD-PSOLA) | **Sintetiza nativamente (TD-PSOLA)**: `mikuv4p.ddi` + `mikuv4p.ddb` (`mikuv4p.zip`) validado em modo `daisy_ddb` com TD-PSOLA preservando formantes (WAV OK). |
| **Vocaloid 6 (V6)** | `.v5db`, `.v6`, `.v6db`, `.vvoice`, `.v6voice`, `.vbank`, `v6voice.json`, `ai_config.json`, WAV aberto | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid6.so` (C ABI v1) | **WAV aberto validado** (`mode=open_wav`); inferência de modelos IA/ONNX proprietários Vocaloid 6 permanece pendente. |
| **Vocaloid 7 (V7)** | `.vmanifest`, `.v7`, `.v7db`, `.v7voice`, `.vtb2`, `v7voice.json`, `vocaloid7.json`, `dvqm.dat`, Daisy `.ddi`+`.ddb`, WAV aberto | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid7.so` (C ABI v1 `v7_*` + Daisy TD-PSOLA + WAV aberto) | **Seleção direta de arquivos V7 adicionada na UI** (`.v7`, `.v7db`, `.v7voice`, `.vtb2`) + Daisy `.ddi`+`.ddb` e WAV aberto sintetizando nativamente via `libvocaloid7.so`; bancos `.vtb2` criptografados permanecem silenciosos (`mode=unavailable`, sem substituição artificial). |
| **UTAU & DiffSinger** | `character.txt`/`oto.ini`, `dsconfig.yaml`/ONNX, `.zip/.uar` | `builtin:utau` / `builtin:diffsinger` | `libworldline.so` + `libonnxruntime.so` (1.29.0) | **Validados**: `libworldline.so` e `libonnxruntime.so` `1.29.0` integrados ao APK universal 16 KB aligned. |

## Carregamento e compatibilidade da versão 2.0.27

- A resolução OpenSV encontra primeiro os modelos nos diretórios locais e ancestrais conforme a ordem do motor nativo, evita enumerar outros bancos quando a cobertura está completa e reutiliza o manifesto em cada verificação. Continua verificando a arquitetura real de cada modelo, inclusive quando o nome varia em maiúsculas/minúsculas.
- Na medição local dos 94 bancos Flat, a mediana de resolução de caminhos caiu de 87,8 ms para 21,6 ms e a validação dos modelos caiu de 115,6 ms para 26,5 ms. Essas medições cobrem a resolução dos modelos, não todo o tempo de síntese.
- O catálogo RynthVX fornece metadados DNNI v3 sem preparar o modelo acústico completo; a mediana local de leitura das oito revisões caiu de 113,9 ms para 3,6 ms. Os modos vocais adicionais definidos nos modelos são carregados quando o cantor é utilizado (incluindo Nakajima da GUMI AI 2). Avatares dos bancos internos são lidos no plano de fundo.
- Foram exercitadas as revisões 201 e 205 de Teto AI 2, GUMI AI 2 e Yi Xi 2, além da revisão 205 de Camila e Thiago. Todas sintetizaram o exercício de três notas com periodicidade entre 0,88 e 0,98.
- A descoberta Vocaloid encontra manifestos em pacotes com até seis níveis de diretório. Arquivos contendo apenas instaladores ou bibliotecas Windows são identificados antes de serem extraídos para a biblioteca de cantores.

## Compatibilidade e carregamento da versão 2.0.26

- Os pacotes Camila e Thiago fornecidos possuem a revisão original 205, um arquivo `m` e um modelo DNNI v3 por banco. O importador conserva cada revisão e consulta o RynthVX para obter nome, idioma principal, idiomas adicionais e modos vocais da configuração original.
- A fonetização em português brasileiro aceita dicas fonéticas explícitas, distingue vogais nasais e abertas, trata `lh`/`nh`, palatalização de `ti`/`di` e redução de vogais finais em palavras. A fonetização de texto com várias palavras e alguns casos de romaji também foi corrigida.
- O cache RynthVX retém o banco preparado mais recente e invalida o conteúdo quando os arquivos do banco ou dos modelos de duração mudam. A leitura de metadados não requer preparação completa do motor. Avatares SynthV são carregados sob demanda.
- Hatsune Miku V6 comercial continua com os modelos VTB2, VPIT e VTMG preservados. O aplicativo detecta e informa que a síntese requer um runtime licenciado compatível com Android; os instaladores Windows fornecidos não atendem a essa dependência.

## Correção SynthV2 da versão 2.0.25

A montagem de pitch do RynthVX descartava os valores previstos quando não havia identificadores de notas do editor em partituras explícitas. O vocoder recebia MIDI 0 (8,1758 Hz) durante toda a frase. A correção conserva a saída original do modelo nos frames sem curva de nota ponderada.

Validação com Kasane Teto AI 2, GUMI AI 2 e Yi Xi 2, usando três vogais japonesas e notas MIDI 60, 64 e 62. Após a correção, os nove trechos de áudio apresentaram periodicidade entre 0,83 e 0,97 próximo ao pitch esperado. O teste automatizado exige periodicidade mínima de 0,75 e verifica também áudio finito.

## Validação de áudio da versão 2.0.24

- Conversão de taxa de amostragem do SynthV por sinc com filtro antialiasing, mantendo duração e alinhamento das notas. O teste de regressão verifica um tom de 1 kHz, a rejeição de um tom de 23,5 kHz na conversão de 48 para 44,1 kHz e a posição de um impulso.
- A auditoria dos 94 bancos Flat 1.4 com vocoders originais produziu áudio finito em todos os bancos em dois cenários de três notas: vogais em MIDI 60/64/67 e sílabas ou palavras no idioma padrão em MIDI 53/69/79. Foram 188 renderizações de 66.150 amostras cada, sem clipping ou silêncio. O pico máximo do segundo cenário foi 0,8202.
- O pacote comercial Hatsune Miku V6 com arquivos originais VTB2, VPIT e VTMG e licença VOCALOID6 é identificado como V6. Sua síntese requer runtime licenciado compatível, ainda indisponível neste projeto.
- No Moto G54 5G (Android API 37, ARM64, páginas de 4 KB), a versão de validação 2.0.23 exportou WAV estéreo de 44,1 kHz com Miku V4P (RMS 0,07959) e Kasane Teto Flat (RMS 0,04785). O teste utilizou exportação de arquivos sem reprodução.

## Principais novidades da versão 2.0.21

1. **Síntese nativa de SynthV 1 AI Lite (`Kasane Teto (Lite)`) no `RynthVX` (`librynthvx.so`, `arm64-v8a` + `x86_64`, 16 KB aligned)**:
   - Adicionado o formato `SynthVBankFormat.SynthV1Lite` (`sv1-lite`) no `OpenUtau.Core` (`SynthVLayoutBridge`, `SynthVSinger`, `SynthVRenderer`, `RynthVNative`).
   - Estendido o runtime `RynthVX` com suporte a módulos `gen2` de duração (`_pdcnv2`, `_durfv1`, `_bc1dv0`, `_resv0`), F0 DDS v0 (`_ddfgv0`, `_f0dsv0`, `_ff0pv1` + sampler `_didsv0`), suavização `sv1_smoothing::Smoother` e vocoding paramétrico LLSM `r2_std::p3::Renderer` com reamostragem 44.1 kHz → 48 kHz.
   - `teto-lite-installer.svpk` agora sintetiza áudio limpo (48 kHz) e gera contorno de pitch (`LoadRenderedPitch`) diretamente no app sem dependências externas.

2. **Cobertura 94/94 (100%) de bancos SynthV Flat 1.4 com vocoders originais**:
   - `InstallSharedDnniModel` e `OrganizeModelsByRole` passam a criar aliases `<md5>.dnni` no diretório compartilhado `models/` para vocoders nomeados de forma descritiva (como os 22 `.dnni` de `vocoder.zip`, que suprem todos os 4 vocoders antes faltantes: `b0dbc93a...`, `3f649ae6...`, `4f4bf0c0...`, `92e5ef5b...`).
   - Pacotes utilitários `Refresh-installer-v100a2..a12.sfpk` (0 `.dnni`, `styles: []`) são promovidos e limpos automaticamente sem criar cantores fantasmas `Refresh`.
   - `RenameToManifestFolderIfSafe` desambigua bancos com o mesmo `name` e versões diferentes (`ANRI Arcane`, `AVER AI 2`, `Muxin AI 2`) como `<Name> (<Version>)`, eliminando pastas GUID e colisões de diretório.

3. **Importação direta de arquivos Vocaloid 7 na UI**:
   - `builtin:vocaloid-pkg` e o seletor de arquivos do `BuiltinSingerSetupViewModel` agora aceitam diretamente `.v7`, `.v7db`, `.v7voice` e `.vtb2` além de arquivos compactados `.zip/.rar/.uar`.

## Principais novidades da versão 2.0.20

1. **Motor nativo clean-room Vocaloid 7 (`libvocaloid7.so`, `arm64-v8a` + `x86_64`, 16 KB aligned, ABI `v7_*`)**:
   - Exporta a C ABI completa (`v7_abi_version`, `v7_voice_open`, `v7_voice_close`, `v7_speakers`, `v7_phonemize`, `v7_render`, `v7_free_buffer`, `v7_free_string`, `v7_last_error`) e integra-se a `VocaloidNativeBridge`, `VocaloidBankReader`, `VocaloidSinger`, `VocaloidRenderer` e `BuiltinSingerInstallTransaction`.
   - Detecta chunks `VQM ` em `.ddi` e arquivos `dvqm.dat` (informado pela arquitetura DSE5/DRS/WBHSM de `DSE7.dll`), além de metadados `.vmanifest`, `v7voice.json`, `vocaloid7.json`, `v7config.json`, `.v7`, `.v7db`, `.v7voice` e `.vtb2`.
   - Bancos Vocaloid 7 com Daisy `.ddi`+`.ddb` legível ou WAV aberto sintetizam nativamente via `libvocaloid7.so`; bancos `.vtb2` criptografados mantêm `LikelyProtected = true` e retornam silêncio limpo sem áudio artificial.

2. **Upgrade TD-PSOLA preservando timbre/formantes no motor Daisy (`libvocaloid4.so`, `libvocaloid6.so`, `libvocaloid7.so`)**:
   - `mix_daisy_slice` foi atualizado para **TD-PSOLA com janela de Hann** nas unidades sonoras (`pitch_track`), mantendo os formantes travados em `formant_ratio` (controlado apenas por `gender`/`tone_shift`, equivalente ao comportamento `KeepTimbre` do DSE) enquanto transpõe o pitch exatamente para `T_target = sr / target_hz`, com vibrato natural sutil, `tension` e `breathiness`/`voicing`.

## Principais novidades da versão 2.0.19

1. **RynthVX Android ABI v3 (`librynthvx.so` `arm64-v8a` + `x86_64`, 16 KB aligned)**:
   - `MobileRenderEnvelope` em `rvx_render_phrase_json_v2` (retrocompatível com `ExplicitScore`) levando curvas de 5 ms para `pitch_delta_cents_5ms`, `breathiness_5ms`, `gender_5ms`, `tension_5ms`, `voicing_5ms`, `tone_shift_5ms` e `vocal_mode_curves_5ms` (em escala percentual `[0..150]` conforme `vocal_modes.rs`).
   - `rvx_list_vocal_modes_json` e `rvx_free_string` para descoberta automática de modos vocais embutidos em bancos SV2 DNNI v3 (`GUMI AI 2`: 8 modos; `Yi Xi 2`: 5 modos; `Kasane Teto AI 2`: 7 modos).
   - `rvx_predict_pitch_json` integrado a `SynthVRenderer.LoadRenderedPitch` para visualização rápida do contorno de F0.
   - `rvx_set_duration_directory` atualizado para `RwLock` (permite instalar modelos de duração em tempo de execução sem reiniciar).
   - `SynthVLayoutBridge.TryMaterializeVersionedSv2Directory` preserva pastas de revisão (`201/`, `205/`) de bancos SV2 descompactados (ex.: `GUMI AI 2`, `Yi Xi 2`) sem achatar `.dnni` para `models/`.

2. **Motor nativo clean-room Vocaloid 4 Daisy (`.ddi` + `.ddb`) em `libvocaloid4.so`**:
   - Leitura direta de tabelas `PHDC`, `STAu`/`STAp` (unidades estacionárias), `ART `/`ARTu`/`ARTp` (transições de difonos), `FRM2` (F0 por frame) e blocos PCM `SND ` (44.1 kHz 16-bit mono) diretamente do `.ddb` sob demanda com cache LRU limitado.
   - `VocaloidBankReader` identifica bancos Daisy legíveis (`HasReadableDaisyDb`) e expõe `mode: "daisy_ddb"`.

3. **Fonetização alinhada às tabelas oficiais (`clf-data/*-phones.txt`)**:
   - **Inglês**: integração com `ArpabetG2p` embutido em `OpenUtau.Core` (CMUdict + G2P neural).
   - **Mandarim**: suporte amplo a Hanzi via `Pinyin.Pinyin.Instance` + símbolos oficiais (`ph`/`th`/`kh`/`tsh`/`ts\`h`/`ts\h`, ditongos `AU`/`@U`/`ia`/`iAU`/`ie`/`i@U`/`ua`/`uo` e codas `:\i`/`:n`/`N`/`r\``).
   - **Cantonês**: iniciais e codas oficiais (`ph`/`th`/`kh`/`tsh`/`kw`/`kwh`, `m=`/`N=`, `:i`/`:u`/`:m`/`:n`/`:N`/`:p_}`/`:t_}`/`:k_}`).
   - **Coreano**: decomposição Hangul e romanização usando exclusivamente símbolos oficiais (`6`, `V`, `e_o`, `M`, `M_`, `4`, `dz\`, `ts\h`, `ts\_h`, `k_t`, `t_t`, `p_t`, `s_t`, `j`).
   - **Espanhol e Português cross-lingual**: símbolos oficiais `spanish-xsampa` (`ch`, `ll`, `sh`, `U`, `I`, `J`, `rr`, `r`, `x`) e fallback automático de letras em português para `spanish-xsampa` quando o banco de voz não declara suporte nativo a `"portuguese"`.

4. **Alinhamento de timeline OpenSV+ e Exportação WAV**:
   - `SynthVRenderer.BuildDurationRequest` insere `"sil"` para offsets iniciais e pausas entre notas para manter pitch, curvas e dinâmica sincronizados com o áudio sintetizado.
   - `PlaybackManager.RenderMixdown` e `RenderToFiles` adquirem `HoldPreRender()`, protegem `MainScheduler` nulo, respeitam `MixFxApplyOnExportMixdown` e criam automaticamente o diretório de destino.
   - `RenderEngine.RenderTracks` passa a incluir faixas `UWavePart` na exportação de stems.

## Investigação das DLLs Windows do Vocaloid 4 e Vocaloid 7

- **Vocaloid 4 (`DSE4.dll`, `Vsq4.dll`, `DSCL4.dll`)**: binários **Windows x86 de 32 bits (`0x014C`)**, compilados com Visual C++ 2012 (`mfc110u.dll`, `MSVCR110.dll`, `MSVCP110.dll`), com dependências ausentes (`DSE4_DFT.dll`, `xerces-c_3_1.dll`).
- **Vocaloid 7 (`DSE7.dll`, versão `7.0.0.1`, 10.8 MB, Yamaha Corporation)**: binário **Windows x86_64 de 64 bits (`MACHINE=0x8664`)**, importando Intel MKL (`DSE_DFT.dll` — `DftiComputeForward`, `DftiComputeBackward`, `LAPACKE_sgels`, ausente) e APIs Win32 (`bcrypt.dll`, `IPHLPAPI.DLL`, `ADVAPI32.dll`, `USER32.dll`). Exporta 18 funções `VIS_DSE_*` e 14 funções `wbhsm_*` (Wideband Harmonic-Stochastic Model / Compact DVQM) e contém RTTI `DSE5::*`/`DRS::*` para a hierarquia Daisy (`PHDC`, `STAu`/`STAp`, `ARTu`/`ARTp`, `VQM `, `FRM2`, `SND `, `dvqm.dat`) com transposição preservando timbre (`AttSpecPitchTranspositionKeepTimbre`). Não contém símbolos ONNX/IA neural para bancos `.vtb2` criptografados.
- Nenhuma DLL Windows pode ser executada nativamente no Android (`arm64-v8a` / Bionic ELF) e nenhuma DLL proprietária é incluída no repositório. Para bancos Daisy não criptografados e WAV aberto, o app utiliza as implementações nativas clean-room `libvocaloid4.so`, `libvocaloid6.so` e `libvocaloid7.so`.

## Dependências faltantes (sem substituição artificial)

Para preservar a identidade vocal original de cada banco, o aplicativo **nunca** substitui um vocoder ausente por outro modelo ou síntese formante artificial. Permanecem pendentes:

1. **Vocaloid 6 IA proprietário e Vocaloid 7 `.vtb2` criptografado**: aguardam runtime nativo Android compatível para os contêineres neurais proprietários (não presentes em `DSE7.dll`).

## Como executar os testes e compilar o APK universal

```bash
dotnet test OpenUtau.Unified.Tests/OpenUtau.Unified.Tests.csproj -c Release --verbosity minimal
dotnet publish OpenUtauMobile.Android/OpenUtauMobile.Android.csproj -c Release -r android-arm64 -p:BuildUniversalApk=false -p:AndroidCreatePackagePerAbi=false -p:Version=2.0.3.0 -p:BuildNumber=20032
```

O APK `2.0.21` foi validado com 70/70 testes automatizados aprovados (incluindo verificação nativa real dos 94 bancos Flat 1.4 + `vocoder.zip`, `Kasane Teto (Lite)` SV1 AI Lite, `Kasane Teto AI 2` / `GUMI AI 2` / `Yi Xi 2` + `modelos de duração.zip` e `mikuv4p.zip`), `zipalign -c -P 16 4`, assinatura v2/v3 e bibliotecas nativas `arm64-v8a` + `x86_64` alinhadas em `0x4000` (16 KB).
