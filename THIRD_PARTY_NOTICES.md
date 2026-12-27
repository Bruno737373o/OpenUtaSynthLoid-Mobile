Third-party notices for code adapted into this repository.

Avalonia Fluent theme source

- Source: https://github.com/AvaloniaUI/Avalonia/tree/12.1.0/src/Avalonia.Themes.Fluent
- Copyright (c) AvaloniaUI OÜ. MIT License.
- License: licenses/Avalonia.Themes.Fluent.MIT.txt
- Adapted XAML resides in OpenUtauMobile/Themes/OpenUtauMobile/{Controls,Accents,Strings,DensityStyles}.
- Changes: local resource URIs/private theme names, complete independent entry point,
  semantic palettes, shared button templates, input/state/cursor handling and metrics.
- The pinned commit, original SHA-256 hashes and template contracts are recorded in
  OpenUtauMobile/Themes/OpenUtauMobile/UPSTREAM.json.

OpenUtau.Core

- Source project: OpenUtau
- License: MIT License
- License file retained in repository: licenses/OpenUtau.MIT.txt
- Scope: the OpenUtau.Core project and the code that depends on it remain subject to the MIT terms from the upstream project.

HifiSampler

- Source project: hifisampler
- Source location used during development: hifisampler-main/hifisampler-main
- License: Apache License 2.0
- Files in this repository containing adapted logic:
  - OpenUtau.Plugin.Builtin/HifiSampler/HifiSamplerDsp.cs
  - OpenUtau.Plugin.Builtin/HifiSampler/HifiSamplerRenderer.cs
- Nature of changes: the original Python-based pipeline was adapted and rewritten for OpenUtauMobile2 in C#, integrated into the renderer architecture, and modified for the project's runtime, dependency, and rendering systems.

The full license text used for this dependency is included in licenses/HifiSampler.Apache-2.0.txt.

OpenUTAU++

- Source: https://github.com/aish22811-art/OpenUTAU-Plus-Plus, commit `9321ae3da78aad361c40c51ae6cc420d023aa33b`.
- License: MIT, Copyright (c) 2014 StAkira; see licenses/OpenUtau.MIT.txt.
- Adapted behavior: explicit lyric phonemes, per-note language prefixes, contiguous extender handling, and VOCALOID7 manifest voice-type metadata.
- OpenV6 native code for explicitly registered custom TrainV6 models: revision `ba5aa837551f8b7a61a8f7059e4f1cff9bca19d9`, `native/vocaloid/openv6/`. The upstream MIT license is retained in that directory. The mobile adapter replaces the upstream C API's speaker guessing with explicit NPIdx registration.

RynthVX

- Source: https://github.com/ItsPoofy/rynthvx, version 1.3.0.
- License: MIT, Copyright (c) 2026 rynthvx. See licenses/RynthVX.MIT.txt.
- Adaptation: Android C ABI for shared duration model selection and DNNI v3 rendering with sample rate and timeline metadata.
