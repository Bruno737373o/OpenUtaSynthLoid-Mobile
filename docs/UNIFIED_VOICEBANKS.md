# OpenUtaSynthLoid Unified Mobile 2.0.20

Este aplicativo unifica `OpenUtaSynthLoid-Mobile`, `OpenSV-Flat` (OpenSV+ C ABI v3), `RynthVX` (Android ABI v3), `Vocaloid 4/6/7` (clean-room DSE/Daisy DDB/DDI com TD-PSOLA + WAV aberto), `UTAU` e `DiffSinger` (ONNX Runtime) em um único APK universal Android (`arm64-v8a` e `x86_64`, alinhado para páginas de 16 KB no Android 17 / API 37).

## Matriz de motores e formatos

| Motor | Formatos de importação | Instalação no app | Engine nativo (`arm64-v8a` + `x86_64`) | Estado real validado (2.0.20) |
|---|---|---|---|---|
| **SynthV 2 (SV2 DNNI v3)** | `.svpk2`, `.svpk`, pastas/ZIPs versionados (`201/`, `205/`), `configs.txt`/`meta.json`, `.dnni` | `builtin:synthv-pkg` / `builtin:synthv` | `librynthvx.so` (RynthVX ABI v3) | **Sintetiza no Android 17**: `Kasane Teto AI 2` (rev 201/205), `GUMI AI 2` (rev 201/205) e `Yi Xi 2` (rev 201/205) validados com modelos de duração, modos vocais, `pitchDelta`, expressões, predição de pitch e exportação WAV. |
| **SynthV Flat (1.4)** | `.sfpk` (`.dnni` + `opensv-voice.json`), `.zip` | `builtin:synthv-pkg` / `builtin:synthv` | `libopensv_native.so` (OpenSV+ C ABI v3) | **54 de 54 bancos** com os 4 modelos correspondentes (`Refresh-installer-v100a1.sfpk`) **sintetizaram com WAV OK no ARM64 físico (`moto g54 5G`, Android 17)** (`54/54`, `0` falhas); **40 bancos** aguardam os 4 vocoders originais faltantes (mantidos silenciosos para preservar a identidade vocal). |
| **SynthV 1 (SV1 / Standard)** | `.svpk`, `voice.nofs` (NOFS v10), `clf-data`, `f0.dnni` | `builtin:synthv-pkg` / `builtin:synthv` | `libopensv_native.so` (SV1 AI) / `librynthvx.so` (`rvx_render_r2_std_json`) | Importação SV1 AI e R2Std (`sv1-std`) suportada. `Kasane Teto (Lite)` (`teto-lite-installer.svpk`) é importada corretamente, mas sua variante R1/Lite NOFS apresenta esquema de flags incompatível com `r2_std` LCOD72 (`configuration flag cardinality/type`). |
| **Vocaloid 4 (V4)** | `.ddb` + `.ddi` (Daisy), WAV aberto, `voice.xml`, `v4voice.json`, `.zip/.rar/.uar` | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid4.so` (C ABI v1 + motor clean-room Daisy TD-PSOLA) | **Sintetiza no Android 17 (TD-PSOLA)**: `mikuv4p.ddi` + `mikuv4p.ddb` validado no `moto g54 5G` em modo `daisy_ddb` com TD-PSOLA preservando formantes (74.971 amostras @ 44.1 kHz, RMS 0.1277, peak 0.6403, WAV OK). |
| **Vocaloid 6 (V6)** | `.v5db`, `.v6`, `.v6db`, `.vvoice`, `.v6voice`, `.vbank`, `v6voice.json`, `ai_config.json`, WAV aberto | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid6.so` (C ABI v1) | **WAV aberto validado no ARM64 físico** (`mode=open_wav`, 33.075 amostras @ 44,1 kHz, RMS 0.212, WAV OK); inferência de modelos IA/ONNX proprietários Vocaloid 6 permanece pendente. |
| **Vocaloid 7 (V7)** | `.vmanifest`, `.v7`, `.v7db`, `.v7voice`, `.vtb2`, `v7voice.json`, `vocaloid7.json`, `dvqm.dat`, Daisy `.ddi`+`.ddb`, WAV aberto | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid7.so` (C ABI v1 `v7_*` + Daisy TD-PSOLA + WAV aberto) | **Validado no ARM64 físico (`moto g54 5G`, Android 17)**: Daisy `.ddi`+`.ddb` (`mode=daisy_ddb`, 74.971 amostras, RMS 0.1277, WAV OK) e WAV aberto (`mode=open_wav`, RMS 0.2219, WAV OK) sintetizam nativamente; bancos `.vtb2` criptografados permanecem silenciosos (`mode=unavailable`, sem substituição artificial). |
| **UTAU & DiffSinger** | `character.txt`/`oto.ini`, `dsconfig.yaml`/ONNX, `.zip/.uar` | `builtin:utau` / `builtin:diffsinger` | Resampler nativo + `libonnxruntime.so` (1.29.0) | **Validados no ARM64 físico**: `libworldline.so` (análise F0 + síntese 22.051 amostras @ 44,1 kHz, RMS 0.702, WAV OK) e `libonnxruntime.so` `1.29.0` (`OrtGetApiBase` + `api17=ready`). |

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

1. **4 vocoders SynthV Flat 1.4 originais** (ausentes nos pacotes locais; bloqueiam 40 dos 94 bancos Flat 1.4):
   - `3f649ae6cb04ee4f7e9a7ed72ee29928.dnni`
   - `4f4bf0c0ae33571c79e21b1c25993e15.dnni`
   - `92e5ef5b10e68bef3c1fb03c880e6be2.dnni`
   - `b0dbc93ad9636601a8a24425788a884e.dnni`
   *(Nota: `GUMI` e `Yi Xi` sintetizam nativamente em alta qualidade através de seus bancos SynthV 2 DNNI v3 `GUMI AI 2` e `Yi Xi 2` via RynthVX ABI v3.)*
2. **Vocaloid 6 IA proprietário e Vocaloid 7 `.vtb2` criptografado**: aguardam runtime nativo Android compatível para os contêineres neurais proprietários (não presentes em `DSE7.dll`).
3. **SynthV 1 Lite (`teto-lite-installer.svpk`)**: requer suporte ao esquema de flags R1/Lite NOFS no `r2_std` do RynthVX.

## Como executar os testes e compilar o APK universal

```powershell
dotnet test OpenUtau.Unified.Tests/OpenUtau.Unified.Tests.csproj -c Release --verbosity minimal
dotnet publish OpenUtauMobile.Android/OpenUtauMobile.Android.csproj -c Release -p:BuildUniversalApk=true -p:Version=2.0.20 -p:BuildNumber=20020
```

O APK `2.0.20` foi validado com 61/61 testes automatizados aprovados, `zipalign -c -P 16 4`, assinatura v2/v3, bibliotecas nativas `arm64-v8a` + `x86_64` alinhadas em `0x4000` (16 KB) e execução + síntese real com exportação WAV no dispositivo físico Android 17 `arm64-v8a` (`moto g54 5G`, API 37) com `0` falhas nativas em todos os motores (`librynthvx.so`, `libopensv_native.so`, `libvocaloid4.so`, `libvocaloid6.so`, `libvocaloid7.so`, `libworldline.so`, `libonnxruntime.so`).
