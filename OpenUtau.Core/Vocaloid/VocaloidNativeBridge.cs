// Native bridge for libvocaloid4.so (Vocaloid 4) and libvocaloid6.so (Vocaloid 6).
// Exposes the full C ABI including voice handle lifecycle, rendering, phonemization, and speaker listing,
// behind an injectable IVocaloidNativeBackend interface for deterministic unit testing.
using System;
using System.Runtime.InteropServices;
using Serilog;

namespace OpenUtau.Core.Vocaloid {

    public interface IVocaloidNativeBackend {
        bool IsAvailable(VocaloidBankFamily family);
        IntPtr OpenVoice(VocaloidBankFamily family, string bankDir, out string error);
        void CloseVoice(VocaloidBankFamily family, IntPtr handle);
        bool TryRender(VocaloidBankFamily family, IntPtr handle, string scoreJson, out float[] samples, out string error);
        string? Phonemize(VocaloidBankFamily family, IntPtr handle, string lyric);
        string? GetSpeakersJson(VocaloidBankFamily family, IntPtr handle);
    }

    internal sealed class PInvokeVocaloidBackend : IVocaloidNativeBackend {
        public static PInvokeVocaloidBackend Instance { get; } = new();

        private const string LibV4 = "vocaloid4";
        private const string LibV6 = "vocaloid6";
        private const string LibV7 = "vocaloid7";

        private bool? v4Available;
        private bool? v6Available;
        private bool? v7Available;

        // ── libvocaloid4.so ───────────────────────────────────────────────────
        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint v4_abi_version();

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v4_last_error();

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v4_voice_open([MarshalAs(UnmanagedType.LPUTF8Str)] string bankDir);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v4_voice_close(IntPtr handle);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v4_render(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string scoreJson, out nuint outLen);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v4_free_buffer(IntPtr ptr, nuint len);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v4_phonemize(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string lyric,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? language);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v4_speakers(IntPtr handle);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v4_free_string(IntPtr ptr);

        // ── libvocaloid6.so ───────────────────────────────────────────────────
        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint v6_abi_version();

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v6_last_error();

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v6_voice_open([MarshalAs(UnmanagedType.LPUTF8Str)] string bankDir);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v6_voice_close(IntPtr handle);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v6_render(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string scoreJson, out nuint outLen);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v6_free_buffer(IntPtr ptr, nuint len);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v6_phonemize(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string lyric,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? language);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v6_speakers(IntPtr handle);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v6_free_string(IntPtr ptr);

        // ── libvocaloid7.so ───────────────────────────────────────────────────
        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint v7_abi_version();

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v7_last_error();

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v7_voice_open([MarshalAs(UnmanagedType.LPUTF8Str)] string bankDir);

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v7_voice_close(IntPtr handle);

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v7_render(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string scoreJson, out nuint outLen);

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v7_free_buffer(IntPtr ptr, nuint len);

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v7_phonemize(
            IntPtr handle,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string lyric,
            [MarshalAs(UnmanagedType.LPUTF8Str)] string? language);

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v7_speakers(IntPtr handle);

        [DllImport(LibV7, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v7_free_string(IntPtr ptr);

        public bool IsAvailable(VocaloidBankFamily family) {
            if (family == VocaloidBankFamily.Vocaloid7) {
                if (v7Available.HasValue) return v7Available.Value;
                try {
                    v7Available = v7_abi_version() >= 1;
                } catch (Exception e) {
                    Log.Warning(e, "Native libvocaloid7.so not available.");
                    v7Available = false;
                }
                return v7Available.Value;
            }
            if (family == VocaloidBankFamily.Vocaloid6) {
                if (v6Available.HasValue) return v6Available.Value;
                try {
                    v6Available = v6_abi_version() >= 1;
                } catch (Exception e) {
                    Log.Warning(e, "Native libvocaloid6.so not available.");
                    v6Available = false;
                }
                return v6Available.Value;
            } else {
                if (v4Available.HasValue) return v4Available.Value;
                try {
                    v4Available = v4_abi_version() >= 1;
                } catch (Exception e) {
                    Log.Warning(e, "Native libvocaloid4.so not available.");
                    v4Available = false;
                }
                return v4Available.Value;
            }
        }

        public IntPtr OpenVoice(VocaloidBankFamily family, string bankDir, out string error) {
            error = string.Empty;
            if (!IsAvailable(family) || string.IsNullOrWhiteSpace(bankDir)) {
                string libName = family switch {
                    VocaloidBankFamily.Vocaloid7 => "libvocaloid7.so",
                    VocaloidBankFamily.Vocaloid6 => "libvocaloid6.so",
                    _ => "libvocaloid4.so",
                };
                error = $"Native {libName} unavailable or invalid bank directory.";
                return IntPtr.Zero;
            }
            try {
                IntPtr handle = family switch {
                    VocaloidBankFamily.Vocaloid7 => v7_voice_open(bankDir),
                    VocaloidBankFamily.Vocaloid6 => v6_voice_open(bankDir),
                    _ => v4_voice_open(bankDir),
                };
                if (handle == IntPtr.Zero) {
                    error = ReadString(family switch {
                        VocaloidBankFamily.Vocaloid7 => v7_last_error(),
                        VocaloidBankFamily.Vocaloid6 => v6_last_error(),
                        _ => v4_last_error(),
                    });
                }
                return handle;
            } catch (Exception e) {
                error = e.Message;
                return IntPtr.Zero;
            }
        }

        public void CloseVoice(VocaloidBankFamily family, IntPtr handle) {
            if (handle == IntPtr.Zero) return;
            try {
                if (family == VocaloidBankFamily.Vocaloid7) v7_voice_close(handle);
                else if (family == VocaloidBankFamily.Vocaloid6) v6_voice_close(handle);
                else v4_voice_close(handle);
            } catch (Exception e) {
                Log.Warning(e, "VocaloidNativeBridge: close failed for {Family}", family);
            }
        }

        public bool TryRender(VocaloidBankFamily family, IntPtr handle, string scoreJson, out float[] samples, out string error) {
            samples = Array.Empty<float>();
            error = string.Empty;
            if (handle == IntPtr.Zero || string.IsNullOrWhiteSpace(scoreJson)) {
                error = "Invalid Vocaloid voice handle or score JSON.";
                return false;
            }
            try {
                nuint len;
                IntPtr ptr = family switch {
                    VocaloidBankFamily.Vocaloid7 => v7_render(handle, scoreJson, out len),
                    VocaloidBankFamily.Vocaloid6 => v6_render(handle, scoreJson, out len),
                    _ => v4_render(handle, scoreJson, out len),
                };
                if (ptr == IntPtr.Zero || len == 0) {
                    error = ReadString(family switch {
                        VocaloidBankFamily.Vocaloid7 => v7_last_error(),
                        VocaloidBankFamily.Vocaloid6 => v6_last_error(),
                        _ => v4_last_error(),
                    });
                    return false;
                }
                try {
                    int count = checked((int)len);
                    samples = new float[count];
                    Marshal.Copy(ptr, samples, 0, count);
                    return true;
                } finally {
                    if (family == VocaloidBankFamily.Vocaloid7) v7_free_buffer(ptr, len);
                    else if (family == VocaloidBankFamily.Vocaloid6) v6_free_buffer(ptr, len);
                    else v4_free_buffer(ptr, len);
                }
            } catch (Exception e) {
                error = e.Message;
                return false;
            }
        }

        public string? Phonemize(VocaloidBankFamily family, IntPtr handle, string lyric) =>
            Phonemize(family, handle, lyric, null);

        public string? Phonemize(VocaloidBankFamily family, IntPtr handle, string lyric, string? language) {
            if (handle == IntPtr.Zero || string.IsNullOrWhiteSpace(lyric)) return null;
            try {
                IntPtr ptr = family switch {
                    VocaloidBankFamily.Vocaloid7 => v7_phonemize(handle, lyric, language),
                    VocaloidBankFamily.Vocaloid6 => v6_phonemize(handle, lyric, language),
                    _ => v4_phonemize(handle, lyric, language),
                };
                if (ptr == IntPtr.Zero) return null;
                try {
                    return ReadString(ptr);
                } finally {
                    if (family == VocaloidBankFamily.Vocaloid7) v7_free_string(ptr);
                    else if (family == VocaloidBankFamily.Vocaloid6) v6_free_string(ptr);
                    else v4_free_string(ptr);
                }
            } catch {
                return null;
            }
        }

        public string? GetSpeakersJson(VocaloidBankFamily family, IntPtr handle) {
            if (handle == IntPtr.Zero) return null;
            try {
                IntPtr ptr = family switch {
                    VocaloidBankFamily.Vocaloid7 => v7_speakers(handle),
                    VocaloidBankFamily.Vocaloid6 => v6_speakers(handle),
                    _ => v4_speakers(handle),
                };
                if (ptr == IntPtr.Zero) return null;
                try {
                    return ReadString(ptr);
                } finally {
                    if (family == VocaloidBankFamily.Vocaloid7) v7_free_string(ptr);
                    else if (family == VocaloidBankFamily.Vocaloid6) v6_free_string(ptr);
                    else v4_free_string(ptr);
                }
            } catch {
                return null;
            }
        }

        private static string ReadString(IntPtr ptr) =>
            ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
    }

    public static class VocaloidNativeBridge {
        public static bool IsV4Available => PInvokeVocaloidBackend.Instance.IsAvailable(VocaloidBankFamily.Vocaloid4);
        public static bool IsV6Available => PInvokeVocaloidBackend.Instance.IsAvailable(VocaloidBankFamily.Vocaloid6);
        public static bool IsV7Available => PInvokeVocaloidBackend.Instance.IsAvailable(VocaloidBankFamily.Vocaloid7);

        public static bool TryRenderPhrase(
            VocaloidBankFamily family,
            string bankDir,
            string scoreJson,
            out float[] samples,
            out string error) {
            samples = Array.Empty<float>();
            if (VocaloidBankReader.InspectBankDirectory(bankDir)?.RequiresVocaloidRuntime == true) {
                error = "Compatible licensed Vocaloid runtime unavailable.";
                return false;
            }
            var backend = PInvokeVocaloidBackend.Instance;
            IntPtr handle = backend.OpenVoice(family, bankDir, out error);
            if (handle == IntPtr.Zero) {
                return false;
            }
            try {
                return backend.TryRender(family, handle, scoreJson, out samples, out error);
            } finally {
                backend.CloseVoice(family, handle);
            }
        }
    }
}
