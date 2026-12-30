# RynthVX Android ABI 5

The checked-in Android libraries were built from [rynthvx-android](https://github.com/Bruno737373o/rynthvx-android) commit `4a57cf67fc287dcd3d03ac18237d8912e0670308` (RynthVX 1.3.0) with ABI v3 extensions on top of `android-abi-v2.patch`. To reproduce the ABI v3 build from that checkout, copy `c_bridge.rs` into `src/c_bridge.rs` and `duration_models.rs` into `src/synthesis/duration_models.rs`, and mark `std_phonemes` (`src/synthesis/mod.rs`), `models` (`src/synthesis/engine/mod.rs`), and `pitch_track` (`src/synthesis/engine/models.rs`) as `pub(crate)`.

Apply `pitch-assembly-fix.patch` to the RynthVX source after the ABI v3 changes. It preserves the model's pitch at frames without an editor note ID or weighted note curve, preventing a constant MIDI-zero (8.18 Hz) excitation in explicit mobile scores.

ABI v4 preserves all ABI v3 functions and exposes `rvx_describe_voice_json` for the original model's voice configuration (name, vendor, version, default language, supported languages and styles). The native bridge retains the most recently prepared voice and invalidates it when bank or shared duration files change.

Apply `catalog-metadata-fast-path.patch` alongside `pitch-assembly-fix.patch` before rebuilding. ABI v5 adds `rvx_describe_catalog_json`, which reuses the existing resource catalog's configuration reader for DNNI v3 revisions. The ABI v4 describe operation remains complete, including embedded vocal modes. The mobile caller loads the additional modes on first use of a singer.

ABI v3 preserves all ABI v2 entry points (`rvx_set_duration_directory`, `rvx_render_phrase_json_v2`, `rvx_free_buffer`, `rvx_last_error`) and adds:
- Dynamic runtime updates to `rvx_set_duration_directory` (`RwLock` backing).
- `MobileRenderEnvelope` support in `rvx_render_phrase_json_v2` (backwards-compatible with bare `ExplicitScore`) for 5 ms `pitch_midi_5ms`, `pitch_delta_cents_5ms`, `breathiness_5ms`, `gender_5ms`, `tension_5ms`, `voicing_5ms`, `tone_shift_5ms`, and `vocal_mode_curves_5ms`.
- `rvx_free_string` and `rvx_list_vocal_modes_json` for embedded vocal-mode discovery.
- `rvx_predict_pitch_json` for fast Duration+Pitch contour preview (`LoadRenderedPitch`).
- `rvx_render_r2_std_json` for SynthV 1 Standard (`LCOD72`/`LLSM`) NOFS voicebanks using shared `clf-data` and `f0.dnni`.
- Native SynthV 1 AI Lite (`.type = "mu"`, `model_duration_arch = "gen2"`, `model_timbre_arch = "dds"`, empty `model_vocoder`, e.g. `Kasane Teto (Lite)`) synthesis via `rvx_render_phrase_json_v2` and `rvx_predict_pitch_json`, combining gen2 duration (`_pdcnv2`/`_durfv1`), v0 DDS F0 (`_ddfgv0`/`_f0dsv0`/`_ff0pv1`), DDS timbre, and parametric LLSM `p3` vocoding resampled to 48 kHz.

Build with Rust 1.99.0, NDK 30.0.16248370, and Android API 29 or later. Set `CC`, `AR` and the Cargo target linker to the NDK compiler and `llvm-ar` appropriate for each target. For `aarch64-linux-android` use `aarch64-linux-android29-clang`; for `x86_64-linux-android` use `x86_64-linux-android29-clang`. Set `CARGO_TARGET_<TARGET>_RUSTFLAGS` to `-C link-arg=-Wl,-z,max-page-size=16384`, then run:

```sh
cargo rustc --locked --release --target aarch64-linux-android --lib -- -C codegen-units=16 -C lto=off -C opt-level=1
cargo rustc --locked --release --target x86_64-linux-android --lib -- -C codegen-units=16 -C lto=off -C opt-level=1
```

Strip debug symbols with the NDK `llvm-strip --strip-unneeded` and copy the resulting `librynthvx.so` files to `OpenUtauMobile.Android/libs/arm64-v8a/` and `OpenUtauMobile.Android/libs/x86_64/` respectively. Confirm ELF LOAD segment alignment of `0x4000` and the `rvx_abi_version`, `rvx_render_phrase_json_v2`, `rvx_predict_pitch_json`, `rvx_list_vocal_modes_json`, and `rvx_render_r2_std_json` exports.

The license is retained in `licenses/RynthVX.MIT.txt` and packaged in the Android app.
