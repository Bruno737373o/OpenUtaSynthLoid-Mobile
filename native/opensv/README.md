# OpenSV+ Android compatibility

The bundled libraries use the OpenSV+ source from [OpenSV-Flat](https://github.com/heckerchar234-bot/OpenSV-Flat), commit `a42512af605c95cc06521add0ebd5bc247e89e99`.

To rebuild, place its `vendor/opensv-plus` directory (including the JUCE dependency) in the same location in this repository. Apply `android-compat.patch` at the root of that directory. The patch preserves the five changed source files used to compile the bundled libraries. Set `BuildOpenSvFromSource=true` when publishing Android, or set `OPENSV_SOURCE_DIR` for the native source builder. The standard APK build uses the checked-in native libraries.

The source changes improve model resolution and phoneme/feature compatibility. When a required vocoder is absent, a shared substitute may produce a different timbre. Use each voicebank's required local model for accurate model matching.
