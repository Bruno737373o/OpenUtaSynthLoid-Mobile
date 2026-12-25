# OpenUtaSynthLoid Unified Mobile 2.0.14

Este aplicativo unifica `OpenUtaSynthLoid-Mobile` e `OpenSV-Flat` em uma única base móvel OpenUtau (Avalonia/.NET 11), com importação e renderização dos formatos abaixo.

| Motor | Formatos de importação | Instalação no app | Engine nativo (Android arm64 e x86_64) |
|---|---|---|---|
| **SynthV 1 (SV1)** | `.svpk`, `voice.nofs` (NOFS v10), `.zip/.rar/.uar` | `builtin:synthv-pkg` / `builtin:synthv` | `libopensv_native.so` (OpenSV+ C ABI v3) |
| **SynthV Flat** | `.sfpk` (modelos `.dnni` + `opensv-voice.json`), `.zip` | `builtin:synthv-pkg` / `builtin:synthv` | `libopensv_native.so` (OpenSV+ C ABI v3) |
| **SynthV 2 (SV2)** | `.svpk2`, `.svpk` v2, `voice.json` (`model_files`), `opensv-voice.json`, `.dnni`, `.zip/.rar/.uar` | `builtin:synthv` / `builtin:synthv-pkg` | OpenSV+ C ABI v3 ou RynthVX ABI 2 para DNNI v3 |
| **Vocaloid 4 (V4)** | `.ddb`, `.ddi`, `.vvd`, `.vdb`, `.v4db`, `voice.xml`, `v4voice.json`, `.zip/.rar/.uar` | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid4.so` (C ABI v1) |
| **Vocaloid 6 (V6)** | `.v5db`, `.v6`, `.v6db`, `.vvoice`, `.v6voice`, `.vbank`, `v6voice.json`, `ai_config.json`, ONNX, `.zip/.rar/.uar` | `builtin:vocaloid-pkg` / `builtin:vocaloid` | `libvocaloid6.so` (C ABI v1) |

A síntese neural de SynthV depende dos modelos originais que correspondem ao identificador exigido pelo banco, incluindo o vocoder. Se faltarem modelos, a reprodução fica silenciosa. O RynthVX valida e seleciona modelos de duração locais compatíveis com a revisão DNNI v3. A Teto AI 2 nas revisões 201 e 205 foi validada com os respectivos modelos de duração no Android 17 x86_64. A revisão 205 foi testada dentro do aplicativo, inclusive na exportação WAV. As curvas de pitch e os modos vocais ainda precisam de integração com o caminho RynthVX. Os motores Vocaloid V4/V6 atuais reproduzem as amostras WAV abertas do banco quando disponíveis para os fonemas solicitados. A inferência ONNX Vocaloid e a síntese a partir dos modelos proprietários originais ainda estão pendentes. O Vocaloid 7 possui importação de metadados, com reprodução desabilitada até a disponibilidade de um motor compatível.

Os bancos de voz e modelos de duração são importados localmente pelo usuário. Para instalar os modelos DNNI v3 compartilhados, selecione o instalador SynthV/SynthV2 e o ZIP que contém os arquivos `.dnni`.

O instalador DNNI identifica a função do modelo pelo cabeçalho quando a arquitetura é conhecida. A verificação de disponibilidade exige que o identificador e a função de cada modelo coincidam com o documento do banco. As informações do cantor exibem os identificadores dos modelos faltantes. Modelos auxiliares de arquitetura não identificada podem ser armazenados localmente e não são considerados disponíveis para síntese neural.

Para importar um banco Vocaloid 4 composto por `.ddb` e `.ddi`, mantenha os dois arquivos juntos com o mesmo nome-base. O instalador copia automaticamente o par quando ambos estão disponíveis no diretório do arquivo selecionado. Também é possível importar um ZIP que contenha os dois arquivos.

O motor Android precisa de bibliotecas ELF nativas `arm64-v8a` e `x86_64` compatíveis com a ABI C de `libvocaloid4.so`. O arquivo Windows `DSCL4.dll` é um PE de 32 bits dependente de componentes de síntese e runtime Windows, incluindo `Vsq4.dll` e MFC. Sua presença isolada não fornece uma implementação Android do motor original.

O componente `DSE4.dll` do Vocaloid 4 expõe a interface de síntese (`DSECreate`, `DSEStart`, `DSEDoStepSynthesis`) no formato Windows x86 e importa `DSE4_DFT.dll`. O gerenciador de sequências `Vsq4.dll` importa `xerces-c_3_1.dll`. Uma integração exige a API original documentada e as dependências compatíveis com a plataforma de destino.

## Principais melhorias aplicadas na unificação

1. **SynthV 1 / SynthV Flat / SynthV 2 (`OpenUtau.Core/SynthV/`)**:
   - `SynthVVoice` unificado para SV1 (`container`), Flat (`format`/`models`), SV2 (`model_files`) e documentos OpenSV (`duration`/`acoustic`/`vocoder`/`f0`).
   - `SynthVLayoutBridge` centralizado no Core: decodifica NOFS v10, extrai `.svpk` com prefixo de cabeçalho, prepara `.sfpk` Flat (`opensv-voice.json` + `models/{role}/*.dnni`) e cria automaticamente a ponte `opensv-voice.json` para bancos SV2 com `model_files`.
   - `SynthVSinger` sem falsos erros de validação para SV1/Flat/SV2, com suporte a `IDisposable`, avatares/retratos, idiomas cross-lingual (incluindo lançamentos 2025–2026: **Português Brasileiro**, **Coreano**, **Cantonês**, **Espanhol**, **Mandarim**, **Japonês**, **Inglês**) e fonetizadores embutidos (`SynthVAutoPhonemizer`, `SynthVJaPhonemizer`, `SynthVEnPhonemizer`, `SynthVZhPhonemizer`, `SynthVYuePhonemizer`, `SynthVEsPhonemizer`, `SynthVKoPhonemizer`, `SynthVPtPhonemizer`).
   - `SynthVRenderer` com suporte a curvas de expressão (`BREC`, `GENC`, `TENC`, `VOIC`, `SHFC`), **Vocal Modes** (`vm01`..`vm32` -> `controls.vocalModes`), predição de pitch (`LoadRenderedPitch`), reamostragem 48 kHz -> 44.1 kHz, dinâmica (`ApplyDynamics`) e cache de handle nativo.

2. **Vocaloid 4 / Vocaloid 6 (`OpenUtau.Core/Vocaloid/`)**:
   - `VocaloidBankReader` evita falsos positivos em bancos DiffSinger/ENUNU/UTAU/SynthV (`.onnx` isolado sem manifesto Vocaloid não é mais confundido com Vocaloid 6) e lê metadados de `voice.xml` e `v4voice.json`/`v6voice.json`/`vocaloid.json`.
   - `VocaloidRenderer` envia o esquema JSON exato (`sample_rate`, `notes: [{ start_sec, duration_sec, midi_tone, lyric, phoneme }]`) exigido por `libvocaloid4.so` e `libvocaloid6.so`, reutilizando handles nativos em cache.
   - `VocaloidNativeBridge` expõe toda a ABI UTF-8 (`v4_*` e `v6_*`, incluindo `phonemize` e `speakers`).
   - `VocaloidSinger` implementa `TryGetOto` com oto dummy (evitando erro "Oto not found") e carrega avatares/retratos.

3. **App Mobile & Build Android**:
   - `BuiltinSingerInstallTransaction` implementa instalação limpa (sem injetar `character.txt` de UTAU) para `.svpk`, `.sfpk`, `.nofs`, `.dnni`, `.zip` SV2, e pacotes Vocaloid 4/6 (`.ddb`, `.vvoice`, `.v6`, etc.).
   - `ClassicSingerLoader` ignora `USingerType.SynthV` e `USingerType.Vocaloid` para evitar duplicatas na lista de cantores.
   - `vendor/opensv-plus/` e `native/opensv/` do `OpenSV-Flat` integrados em `native/build.py` e `native/NativeBuild.targets`, mantendo `libvocaloid4.so` e `libvocaloid6.so` em `OpenUtauMobile.Android/libs/arm64-v8a/`.

## Como executar os testes

```powershell
dotnet test OpenUtau.Unified.Tests/OpenUtau.Unified.Tests.csproj --logger "console;verbosity=normal"
```

Os testes com o pacote GUMI AI local são opcionais. Para usar um arquivo autorizado em outro diretório, defina `OPENUTA_GUMI_SFPK` com o caminho do pacote `.sfpk`.

## Como compilar o APK Android

Via GitHub Actions (`.github/workflows/build-android.yml`) ou localmente com .NET 11 SDK + Android Workload + Android NDK. As bibliotecas Android das duas arquiteturas estão no repositório. Para gerar um único APK universal:

```bash
dotnet workload install android
dotnet publish OpenUtauMobile.Android/OpenUtauMobile.Android.csproj -c Release -p:BuildUniversalApk=true -p:AndroidKeyStore=false -p:Version=2.0.14-unified -p:BuildNumber=20014
```

O APK 2.0.14 foi validado com `zipalign -c -P 16 4`, assinatura v2/v3, duas arquiteturas nativas e execução no Android 17 (API 37, páginas de memória de 16 KB). O motor ARM64 foi compilado e validado estruturalmente; a reprodução ARM64 ainda precisa de um dispositivo de teste compatível.

Para reconstruir os motores nativos, consulte [RynthVX](../native/rynthvx/README.md), [OpenSV+](../native/opensv/README.md) e o projeto CMake em `native/vocaloid/`.
