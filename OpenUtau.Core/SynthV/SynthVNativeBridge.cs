using System;
using System.Runtime.InteropServices;
using Serilog;

namespace OpenUtau.Core.SynthV {
    public static class SynthVNativeBridge {
        private const string LibName = "rynthvx";
        private static bool? _available;

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint rvx_abi_version();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr rvx_last_error();

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int rvx_install_bank(string sourcePath);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern int rvx_load_voice(string bankDir);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr rvx_render_phrase_json(string bankDir, string phraseJson, out nuint outLen);

        [DllImport(LibName, CallingConvention = CallingConvention.Cdecl)]
        private static extern void rvx_free_buffer(IntPtr ptr, nuint len);

        public static bool IsAvailable {
            get {
                if (_available.HasValue) {
                    return _available.Value;
                }
                try {
                    _available = rvx_abi_version() == 1;
                } catch (Exception e) {
                    Log.Warning(e, "Native librynthvx.so not available; using preview vocoder.");
                    _available = false;
                }
                return _available.Value;
            }
        }

        public static bool TryInstallBank(string sourcePath, out string error) {
            error = string.Empty;
            if (!IsAvailable || string.IsNullOrWhiteSpace(sourcePath)) {
                return false;
            }

            try {
                if (rvx_install_bank(sourcePath) != 0) {
                    error = ReadLastError();
                    Log.Warning($"SynthV native install failed: {error}");
                    return false;
                }
                return true;
            } catch (EntryPointNotFoundException) {
                // Versão antiga do librynthvx.so sem rvx_install_bank — usa fallback em C#.
                return false;
            } catch (Exception e) {
                error = e.Message;
                Log.Warning(e, "SynthV native install threw an exception.");
                return false;
            }
        }

        public static bool TryRenderPhrase(string bankDir, string phraseJson, out float[] samples) {
            samples = Array.Empty<float>();
            if (!IsAvailable || string.IsNullOrWhiteSpace(bankDir) || string.IsNullOrWhiteSpace(phraseJson)) {
                return false;
            }

            try {
                if (rvx_load_voice(bankDir) != 0) {
                    Log.Warning($"SynthV native load failed: {ReadLastError()}");
                    return false;
                }

                IntPtr ptr = rvx_render_phrase_json(bankDir, phraseJson, out nuint len);
                if (ptr == IntPtr.Zero || len == 0) {
                    Log.Warning($"SynthV native render failed: {ReadLastError()}");
                    return false;
                }

                try {
                    int count = checked((int)len);
                    samples = new float[count];
                    Marshal.Copy(ptr, samples, 0, count);
                    return true;
                } finally {
                    rvx_free_buffer(ptr, len);
                }
            } catch (Exception e) {
                Log.Warning(e, "SynthV native bridge threw an exception; falling back to preview.");
                return false;
            }
        }

        private static string ReadLastError() {
            IntPtr ptr = rvx_last_error();
            return ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
        }
    }
}
