using System;
using System.Runtime.InteropServices;
using Serilog;

namespace OpenUtau.Core.Vocaloid {
    public static class VocaloidNativeBridge {
        private const string LibV4 = "vocaloid4";
        private const string LibV6 = "vocaloid6";

        private static bool? _v4Available;
        private static bool? _v6Available;

        // ── libvocaloid4.so ───────────────────────────────────────────────
        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint v4_abi_version();

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v4_last_error();

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr v4_voice_open(string bankDir);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v4_voice_close(IntPtr handle);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr v4_render(IntPtr handle, string scoreJson, out nuint outLen);

        [DllImport(LibV4, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v4_free_buffer(IntPtr ptr, nuint len);

        // ── libvocaloid6.so ───────────────────────────────────────────────
        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern uint v6_abi_version();

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern IntPtr v6_last_error();

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr v6_voice_open(string bankDir);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v6_voice_close(IntPtr handle);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl, CharSet = CharSet.Ansi)]
        private static extern IntPtr v6_render(IntPtr handle, string scoreJson, out nuint outLen);

        [DllImport(LibV6, CallingConvention = CallingConvention.Cdecl)]
        private static extern void v6_free_buffer(IntPtr ptr, nuint len);

        public static bool IsV4Available {
            get {
                if (_v4Available.HasValue) return _v4Available.Value;
                try {
                    _v4Available = v4_abi_version() == 1;
                } catch (Exception e) {
                    Log.Warning(e, "Native libvocaloid4.so not available.");
                    _v4Available = false;
                }
                return _v4Available.Value;
            }
        }

        public static bool IsV6Available {
            get {
                if (_v6Available.HasValue) return _v6Available.Value;
                try {
                    _v6Available = v6_abi_version() == 1;
                } catch (Exception e) {
                    Log.Warning(e, "Native libvocaloid6.so not available.");
                    _v6Available = false;
                }
                return _v6Available.Value;
            }
        }

        public static bool TryRenderPhrase(
            VocaloidBankFamily family,
            string bankDir,
            string scoreJson,
            out float[] samples,
            out string error) {
            return family == VocaloidBankFamily.Vocaloid6
                ? TryRenderV6(bankDir, scoreJson, out samples, out error)
                : TryRenderV4(bankDir, scoreJson, out samples, out error);
        }

        private static bool TryRenderV4(string bankDir, string scoreJson, out float[] samples, out string error) {
            samples = Array.Empty<float>();
            error = string.Empty;
            if (!IsV4Available || string.IsNullOrWhiteSpace(bankDir) || string.IsNullOrWhiteSpace(scoreJson)) {
                error = "Native libvocaloid4.so unavailable or invalid arguments.";
                return false;
            }

            IntPtr handle = IntPtr.Zero;
            try {
                handle = v4_voice_open(bankDir);
                if (handle == IntPtr.Zero) {
                    error = ReadString(v4_last_error());
                    return false;
                }
                IntPtr ptr = v4_render(handle, scoreJson, out nuint len);
                if (ptr == IntPtr.Zero || len == 0) {
                    error = ReadString(v4_last_error());
                    return false;
                }
                try {
                    int count = checked((int)len);
                    samples = new float[count];
                    Marshal.Copy(ptr, samples, 0, count);
                    return true;
                } finally {
                    v4_free_buffer(ptr, len);
                }
            } catch (Exception e) {
                error = e.Message;
                return false;
            } finally {
                if (handle != IntPtr.Zero) v4_voice_close(handle);
            }
        }

        private static bool TryRenderV6(string bankDir, string scoreJson, out float[] samples, out string error) {
            samples = Array.Empty<float>();
            error = string.Empty;
            if (!IsV6Available || string.IsNullOrWhiteSpace(bankDir) || string.IsNullOrWhiteSpace(scoreJson)) {
                error = "Native libvocaloid6.so unavailable or invalid arguments.";
                return false;
            }

            IntPtr handle = IntPtr.Zero;
            try {
                handle = v6_voice_open(bankDir);
                if (handle == IntPtr.Zero) {
                    error = ReadString(v6_last_error());
                    return false;
                }
                IntPtr ptr = v6_render(handle, scoreJson, out nuint len);
                if (ptr == IntPtr.Zero || len == 0) {
                    error = ReadString(v6_last_error());
                    return false;
                }
                try {
                    int count = checked((int)len);
                    samples = new float[count];
                    Marshal.Copy(ptr, samples, 0, count);
                    return true;
                } finally {
                    v6_free_buffer(ptr, len);
                }
            } catch (Exception e) {
                error = e.Message;
                return false;
            } finally {
                if (handle != IntPtr.Zero) v6_voice_close(handle);
            }
        }

        private static string ReadString(IntPtr ptr) =>
            ptr == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUTF8(ptr) ?? string.Empty;
    }
}
