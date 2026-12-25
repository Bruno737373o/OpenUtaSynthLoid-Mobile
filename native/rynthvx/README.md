# RynthVX Android ABI 2

The checked-in Android libraries were built from [rynthvx-android](https://github.com/Bruno737373o/rynthvx-android) commit `4a57cf67fc287dcd3d03ac18237d8912e0670308` (RynthVX 1.3.0). Apply `android-abi-v2.patch` from this directory at the root of that checkout and replace its `Cargo.lock` with the lockfile provided here.

The patch exposes an explicit shared duration directory, supplies the duration condition for compatible DNNI v3 voices, and returns native PCM sample rate and timeline metadata. Models remain local to each installation.

Build with Rust 1.99.0, NDK 30.0.16248370, and Android API 29 or later. Set `CC`, `AR` and the Cargo target linker to the NDK compiler and `llvm-ar` appropriate for each target. For `aarch64-linux-android` use `aarch64-linux-android29-clang`; for `x86_64-linux-android` use `x86_64-linux-android29-clang`. Set `CARGO_TARGET_<TARGET>_RUSTFLAGS` to `-C link-arg=-Wl,-z,max-page-size=16384`, then run:

```sh
cargo rustc --locked --release --target aarch64-linux-android --lib -- -C codegen-units=16 -C lto=off -C opt-level=1
cargo rustc --locked --release --target x86_64-linux-android --lib -- -C codegen-units=16 -C lto=off -C opt-level=1
```

Strip debug symbols with the NDK `llvm-strip --strip-unneeded` and copy the resulting `librynthvx.so` files to `OpenUtauMobile.Android/libs/arm64-v8a/` and `OpenUtauMobile.Android/libs/x86_64/` respectively. Confirm ELF LOAD segment alignment of `0x4000` and the `rvx_render_phrase_json_v2` export.

The license is retained in `licenses/RynthVX.MIT.txt` and packaged in the Android app.
