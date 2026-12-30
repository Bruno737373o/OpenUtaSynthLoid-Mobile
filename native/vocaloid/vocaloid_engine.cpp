// Clean-room Vocaloid 4 (libvocaloid4.so), Vocaloid 6 (libvocaloid6.so), and Vocaloid 7 (libvocaloid7.so)
// native synthesis engine. Supports unencrypted Daisy (.ddi+.ddb) banks with formant-preserving TD-PSOLA,
// VQM/dvqm.dat detection, and recursive open WAV sample discovery (with oto.ini alias support).
// Never bypasses DRM or decrypts proprietary containers (.vtb2 / encrypted V4/V6/V7).

#include <algorithm>
#include <array>
#include <cmath>
#include <cstdint>
#include <cstdlib>
#include <cstring>
#include <deque>
#include <filesystem>
#include <fstream>
#include <memory>
#include <mutex>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>
#ifndef _WIN32
#include <fcntl.h>
#include <unistd.h>
#endif
#include "phoneme_tokens.h"

#ifndef VOCALOID_FAMILY
#define VOCALOID_FAMILY 4
#endif

#if VOCALOID_FAMILY == 6
#include "openv6/local_voice.hpp"
#include "openv6/model_file.hpp"
#include "openv6/speakers.hpp"
#include "openv6/voice_package.hpp"
#include "openv6/util.hpp"
#include "openv6/phonemizer.hpp"
#endif

#if VOCALOID_FAMILY == 7 && defined(HAVE_OPENV7_RS)
#include "openv7_rs/openv7_c_api.h"
#endif

#if defined(_WIN32)
#define V_EXPORT extern "C" __declspec(dllexport)
#else
#define V_EXPORT extern "C" __attribute__((visibility("default")))
#endif

namespace fs = std::filesystem;

namespace {

constexpr double kPi = 3.14159265358979323846;
constexpr double kTwoPi = 2.0 * kPi;

thread_local std::string g_last_error;

void set_error(const std::string& msg) {
    g_last_error = msg;
}

std::string to_lower(std::string s) {
    for (char& c : s) {
        if (c >= 'A' && c <= 'Z') c = static_cast<char>(c - 'A' + 'a');
    }
    return s;
}

std::string trim(const std::string& s) {
    size_t a = 0;
    while (a < s.size() && (s[a] == ' ' || s[a] == '\t' || s[a] == '\r' || s[a] == '\n')) ++a;
    size_t b = s.size();
    while (b > a && (s[b - 1] == ' ' || s[b - 1] == '\t' || s[b - 1] == '\r' || s[b - 1] == '\n')) --b;
    return s.substr(a, b - a);
}

struct WavSample {
    std::vector<float> pcm;
    int sample_rate = 44100;
    double base_hz = 261.63;
};

struct DaisyUnit {
    uint32_t sample_rate = 44100;
    uint32_t sample_count = 0;
    uint64_t pcm_offset = 0;
    double base_hz = 261.63;
};

struct DaisyDatabase {
    fs::path ddb_path;
    uint64_t ddb_size = 0;
#ifndef _WIN32
    int ddb_fd = -1;
#endif
    bool has_vqm = false;
    std::vector<std::string> phonemes;
    std::unordered_map<std::string, uint32_t> exact_phone_to_id;
    std::unordered_map<std::string, uint32_t> lower_phone_to_id;
    std::unordered_map<uint32_t, std::vector<DaisyUnit>> stationary;
    std::unordered_map<uint64_t, std::vector<DaisyUnit>> articulations;
    mutable std::mutex cache_mutex;
    mutable std::unordered_map<uint64_t, std::shared_ptr<const WavSample>> pcm_cache;
    mutable std::deque<uint64_t> pcm_cache_order;

    ~DaisyDatabase() {
#ifndef _WIN32
        if (ddb_fd >= 0) {
            ::close(ddb_fd);
            ddb_fd = -1;
        }
#endif
    }

    static uint64_t pair_key(uint32_t a, uint32_t b) {
        return (static_cast<uint64_t>(a) << 32) | static_cast<uint64_t>(b);
    }

    static uint16_t read_u16(const std::vector<uint8_t>& b, size_t o) {
        return static_cast<uint16_t>(b[o] | (b[o + 1] << 8));
    }
    static uint32_t read_u32(const std::vector<uint8_t>& b, size_t o) {
        return static_cast<uint32_t>(b[o]) | (static_cast<uint32_t>(b[o + 1]) << 8)
             | (static_cast<uint32_t>(b[o + 2]) << 16) | (static_cast<uint32_t>(b[o + 3]) << 24);
    }
    static uint64_t read_u64(const std::vector<uint8_t>& b, size_t o) {
        return static_cast<uint64_t>(read_u32(b, o)) | (static_cast<uint64_t>(read_u32(b, o + 4)) << 32);
    }
    static size_t find_tag(const std::vector<uint8_t>& b, size_t start, size_t end, const char* tag, size_t len) {
        if (end > b.size()) end = b.size();
        if (start + len > end) return std::string::npos;
        for (size_t i = start; i + len <= end; ++i) {
            if (std::memcmp(b.data() + i, tag, len) == 0) return i;
        }
        return std::string::npos;
    }

    static double read_frm2_hz(std::ifstream& ddb, uint64_t ddb_sz, uint64_t frm_off) {
        if (frm_off + 36 > ddb_sz) return 261.63;
        uint8_t hdr[36];
        ddb.seekg(static_cast<std::streamoff>(frm_off), std::ios::beg);
        if (!ddb.read(reinterpret_cast<char*>(hdr), sizeof(hdr))) {
            ddb.clear();
            return 261.63;
        }
        if (std::memcmp(hdr, "FRM2", 4) != 0) return 261.63;
        float hz = 0.0f;
        std::memcpy(&hz, hdr + 32, sizeof(float));
        if (std::isfinite(hz) && hz >= 55.0f && hz <= 1400.0f) return static_cast<double>(hz);
        return 261.63;
    }

    static bool parse_unit(const std::vector<uint8_t>& b, size_t start, size_t end,
                           std::ifstream& ddb, uint64_t ddb_sz, DaisyUnit& out) {
        size_t epr = find_tag(b, start, end, "EpR", 3);
        if (epr == std::string::npos || epr + 12 > end) return false;
        uint32_t frame_count = read_u32(b, epr + 7);
        double median_hz = 261.63;
        if (frame_count > 0 && epr + 11 + 8 <= end) {
            std::vector<double> hz_samples;
            const std::array<uint32_t, 3> idxs = {
                frame_count / 3,
                frame_count / 2,
                (frame_count * 2) / 3
            };
            for (uint32_t fi : idxs) {
                if (fi >= frame_count) continue;
                size_t foff_pos = epr + 11 + static_cast<size_t>(fi) * 8;
                if (foff_pos + 8 <= end) {
                    uint64_t frm_off = read_u64(b, foff_pos);
                    if (frm_off > 0) {
                        double hz = read_frm2_hz(ddb, ddb_sz, frm_off);
                        if (hz >= 55.0 && hz <= 1400.0) hz_samples.push_back(hz);
                    }
                }
            }
            if (!hz_samples.empty()) {
                std::sort(hz_samples.begin(), hz_samples.end());
                median_hz = hz_samples[hz_samples.size() / 2];
            } else {
                uint64_t first_frm_off = read_u64(b, epr + 11);
                if (first_frm_off > 0) median_hz = read_frm2_hz(ddb, ddb_sz, first_frm_off);
            }
        }

        auto try_desc = [&](size_t p) -> bool {
            if (p + 18 > end) return false;
            uint32_t sr = read_u32(b, p);
            uint16_t ch = read_u16(b, p + 4);
            uint32_t n = read_u32(b, p + 6);
            uint64_t off = read_u64(b, p + 10);
            if (sr < 8000 || sr > 192000 || ch != 1 || n < 32 || n > sr * 8) return false;
            if (off + static_cast<uint64_t>(n) * 2ULL > ddb_sz) return false;
            out.sample_rate = sr;
            out.sample_count = n;
            out.pcm_offset = off;
            out.base_hz = median_hz;
            return true;
        };

        if (frame_count <= 200000) {
            size_t expected = epr + 11 + static_cast<size_t>(frame_count) * 8;
            if (try_desc(expected)) return true;
        }
        // Fallback scan for 44100 Hz mono descriptor within unit bounds.
        for (size_t p = epr + 4; p + 18 <= end; ++p) {
            if (b[p] == 0x44 && b[p + 1] == 0xAC && b[p + 2] == 0x00 && b[p + 3] == 0x00
                && b[p + 4] == 0x01 && b[p + 5] == 0x00) {
                if (try_desc(p)) return true;
            }
        }
        return false;
    }

    bool load(const fs::path& ddi_path, const fs::path& ddb_p) {
        std::error_code ec;
        auto ddi_sz = fs::file_size(ddi_path, ec);
        if (ec || ddi_sz < 64 || ddi_sz > 32ULL * 1024ULL * 1024ULL) return false;
        auto ddb_sz = fs::file_size(ddb_p, ec);
        if (ec || ddb_sz < 64) return false;

        std::ifstream ddi_f(ddi_path, std::ios::binary);
        if (!ddi_f) return false;
        std::vector<uint8_t> b(static_cast<size_t>(ddi_sz));
        if (!ddi_f.read(reinterpret_cast<char*>(b.data()), static_cast<std::streamsize>(b.size()))) return false;

        std::ifstream ddb_f(ddb_p, std::ios::binary);
        if (!ddb_f) return false;
        uint8_t ddb_magic[4];
        if (!ddb_f.read(reinterpret_cast<char*>(ddb_magic), 4)) return false;
        if (std::memcmp(ddb_magic, "FRM2", 4) != 0 && std::memcmp(ddb_magic, "SND ", 4) != 0) return false;

        size_t phdc = find_tag(b, 0, std::min<size_t>(b.size(), 4096), "PHDC", 4);
        if (phdc == std::string::npos || phdc + 16 > b.size()) return false;
        uint32_t phdc_count = read_u32(b, phdc + 12);
        if (phdc_count == 0 || phdc_count > 512) return false;

        phonemes.clear();
        exact_phone_to_id.clear();
        lower_phone_to_id.clear();
        size_t p = phdc + 16;
        for (uint32_t i = 0; i < phdc_count && p + 31 <= b.size(); ++i, p += 31) {
            size_t len = 0;
            while (len < 30 && b[p + len] != 0) ++len;
            std::string sym(reinterpret_cast<const char*>(b.data() + p), len);
            phonemes.push_back(sym);
            if (!sym.empty()) {
                exact_phone_to_id.emplace(sym, i);
                lower_phone_to_id.try_emplace(to_lower(sym), i);
            }
        }
        if (phonemes.empty()) return false;

        ddb_path = ddb_p;
        ddb_size = ddb_sz;
#ifndef _WIN32
        if (ddb_fd >= 0) {
            ::close(ddb_fd);
        }
        ddb_fd = ::open(ddb_p.c_str(), O_RDONLY);
#endif
        has_vqm = (find_tag(b, phdc + 16, b.size(), "VQM ", 4) != std::string::npos);

        // Parse STA -> STAu -> STAp stationary units.
        size_t sta_off = find_tag(b, phdc + 16, b.size(), "STA ", 4);
        size_t first_art = find_tag(b, phdc + 16, b.size(), "ART ", 4);
        if (sta_off != std::string::npos) {
            size_t sta_end = (first_art != std::string::npos && first_art > sta_off) ? first_art : b.size();
            size_t stau = sta_off;
            while ((stau = find_tag(b, stau, sta_end, "STAu", 4)) != std::string::npos) {
                size_t next_stau = find_tag(b, stau + 4, sta_end, "STAu", 4);
                size_t u_end = next_stau != std::string::npos ? next_stau : sta_end;
                if (stau + 20 <= u_end) {
                    uint32_t ph_id = read_u32(b, stau + 16);
                    if (ph_id < phonemes.size()) {
                        size_t sp = stau + 4;
                        while ((sp = find_tag(b, sp, u_end, "STAp", 4)) != std::string::npos) {
                            size_t next_sp = find_tag(b, sp + 4, u_end, "STAp", 4);
                            size_t sp_end = next_sp != std::string::npos ? next_sp : u_end;
                            DaisyUnit unit{};
                            if (parse_unit(b, sp, sp_end, ddb_f, ddb_sz, unit)) {
                                stationary[ph_id].push_back(unit);
                            }
                            sp = sp_end;
                        }
                    }
                }
                stau = u_end;
            }
        }

        // Parse ART -> ARTu -> ARTp diphone transition units.
        if (first_art != std::string::npos) {
            uint32_t from_id = 0;
            size_t art = first_art;
            while (art != std::string::npos && from_id < phonemes.size()) {
                size_t next_art = find_tag(b, art + 4, b.size(), "ART ", 4);
                size_t art_end = next_art != std::string::npos ? next_art : b.size();
                size_t au = art + 4;
                while ((au = find_tag(b, au, art_end, "ARTu", 4)) != std::string::npos) {
                    size_t next_au = find_tag(b, au + 4, art_end, "ARTu", 4);
                    size_t au_end = next_au != std::string::npos ? next_au : art_end;
                    if (au + 20 <= au_end) {
                        uint32_t to_id = read_u32(b, au + 16);
                        if (to_id < phonemes.size()) {
                            size_t ap = au + 4;
                            while ((ap = find_tag(b, ap, au_end, "ARTp", 4)) != std::string::npos) {
                                size_t next_ap = find_tag(b, ap + 4, au_end, "ARTp", 4);
                                size_t ap_end = next_ap != std::string::npos ? next_ap : au_end;
                                DaisyUnit unit{};
                                if (parse_unit(b, ap, ap_end, ddb_f, ddb_sz, unit)) {
                                    articulations[pair_key(from_id, to_id)].push_back(unit);
                                }
                                ap = ap_end;
                            }
                        }
                    }
                    au = au_end;
                }
                ++from_id;
                art = next_art;
            }
        }

        return !stationary.empty() || !articulations.empty();
    }

    int resolve_phone_id(const std::string& raw) const {
        std::string s = trim(raw);
        s = trim(std::string(vocaloid_phones::strip_language_prefix(s)));
        if (s.empty()) return -1;
        auto it = exact_phone_to_id.find(s);
        if (it != exact_phone_to_id.end()) return static_cast<int>(it->second);
        std::string low = to_lower(s);
        static const std::unordered_map<std::string, std::string> aliases = {
            {"i:", "i"}, {"u:", "u"}, {"o:", "O"},
            {"u", "M"}, {"uw", "M"}, {"r", "4"}, {"l", "4"}, {"sh", "S"}, {"ch", "tS"},
            {"ny", "J"}, {"hy", "C"}, {"f", "p\\"}, {"ph", "p"}, {"kh", "k"}, {"th", "t"},
            {"bh", "b"}, {"dh", "d"}, {"gh", "g"}, {"v", "b"}, {"l0", "4"},
            {"sil", "Sil"}, {"pau", "Sil"}, {"sp", "Sil"}, {"br", "Asp"}, {"ap", "Asp"},
            {"nn", "N\\"}, {"ng", "N"}, {"aa", "a"}, {"iy", "i"}, {"eh", "e"}, {"ao", "o"},
            {"ow", "o"}, {"jh", "dZ"}, {"y", "j"}, {"hh", "h"}, {"cl", "Sil"},
        };
        if (auto ait = aliases.find(low); ait != aliases.end()) {
            if (auto eit = exact_phone_to_id.find(ait->second); eit != exact_phone_to_id.end()) {
                return static_cast<int>(eit->second);
            }
            if (ait->second == "u") {
                if (auto mit = exact_phone_to_id.find("M"); mit != exact_phone_to_id.end()) {
                    return static_cast<int>(mit->second);
                }
            }
            if (ait->second == "O") {
                if (auto oit = exact_phone_to_id.find("o"); oit != exact_phone_to_id.end()) {
                    return static_cast<int>(oit->second);
                }
            }
        }
        auto lit = lower_phone_to_id.find(low);
        if (lit != lower_phone_to_id.end()) return static_cast<int>(lit->second);
        return -1;
    }

    // Expands English/multilingual X-SAMPA tokens into one or more Daisy PHDC IDs.
    // Preserves native English PHDC tokens verbatim when the voicebank contains them,
    // and cleanly expands diphthongs/vowels/consonants for Japanese-PHDC banks (e.g. Miku V4P).
    std::vector<int> expand_phone_ids(const std::string& raw, const std::string& next_raw) const {
        std::string s = trim(raw);
        s = trim(std::string(vocaloid_phones::strip_language_prefix(s)));
        if (s.empty()) return {};
        if (auto exact = exact_phone_to_id.find(s); exact != exact_phone_to_id.end()) {
            return {static_cast<int>(exact->second)};
        }

        auto push_first = [&](std::vector<int>& dst, std::initializer_list<const char*> candidates) {
            for (const char* c : candidates) {
                if (auto it = exact_phone_to_id.find(c); it != exact_phone_to_id.end()) {
                    dst.push_back(static_cast<int>(it->second));
                    return true;
                }
            }
            return false;
        };

        std::string next_s = trim(std::string(vocaloid_phones::strip_language_prefix(trim(next_raw))));
        bool before_i = (next_s == "i" || next_s == "I" || next_s == "i:" || next_s == "I@" || next_s == "iy" || next_s == "ih");

        std::vector<int> out;
        // English diphthongs and rhotic vowels when missing from PHDC
        if (s == "eI") { push_first(out, {"e"}); push_first(out, {"i"}); return out; }
        if (s == "aI") { push_first(out, {"a"}); push_first(out, {"i"}); return out; }
        if (s == "OI") { push_first(out, {"o"}); push_first(out, {"i"}); return out; }
        if (s == "@U") { push_first(out, {"o"}); push_first(out, {"M", "u"}); return out; }
        if (s == "aU") { push_first(out, {"a"}); push_first(out, {"M", "u"}); return out; }
        if (s == "I@") { push_first(out, {"i"}); push_first(out, {"a"}); return out; }
        if (s == "e@") { push_first(out, {"e"}); push_first(out, {"a"}); return out; }
        if (s == "U@") { push_first(out, {"M", "u"}); push_first(out, {"a"}); return out; }
        if (s == "O@") { push_first(out, {"o"}); push_first(out, {"a"}); return out; }
        if (s == "Q@") { push_first(out, {"a"}); return out; }
        if (s == "@l") { push_first(out, {"a", "o"}); push_first(out, {"4", "l"}); return out; }

        // English monophthongs & cross-lingual vowels
        if (s == "{" || s == "Q" || s == "V" || s == "@" || s == "@r" || s == "6") {
            push_first(out, {"a"});
            return out;
        }
        if (s == "I" || s == "i:") { push_first(out, {"i"}); return out; }
        if (s == "O:" || s == "O") { push_first(out, {"o"}); return out; }
        if (s == "U" || s == "u:" || s == "u") { push_first(out, {"u", "M"}); return out; }
        if (s == "E" || s == "e_o") { push_first(out, {"e"}); return out; }
        if (s == "an") { push_first(out, {"a"}); push_first(out, {"N\\"}); return out; }
        if (s == "en") { push_first(out, {"e"}); push_first(out, {"N\\"}); return out; }
        if (s == "in") { push_first(out, {"i"}); push_first(out, {"N\\"}); return out; }
        if (s == "on") { push_first(out, {"o"}); push_first(out, {"N\\"}); return out; }
        if (s == "un") { push_first(out, {"M", "u"}); push_first(out, {"N\\"}); return out; }

        // Consonants with palatalization before /i/ on Japanese Daisy banks
        if (s == "v") { push_first(out, before_i ? std::initializer_list<const char*>{"b'", "b"} : std::initializer_list<const char*>{"b"}); return out; }
        if (s == "f") { push_first(out, before_i ? std::initializer_list<const char*>{"p\\'", "p\\"} : std::initializer_list<const char*>{"p\\"}); return out; }
        if (s == "T") { push_first(out, before_i ? std::initializer_list<const char*>{"S", "s"} : std::initializer_list<const char*>{"s"}); return out; }
        if (s == "D") { push_first(out, before_i ? std::initializer_list<const char*>{"d'", "d"} : std::initializer_list<const char*>{"d"}); return out; }
        if (s == "r" || s == "l" || s == "l0") {
            push_first(out, before_i ? std::initializer_list<const char*>{"4'", "4"} : std::initializer_list<const char*>{"4"});
            return out;
        }
        if (s == "ph") { push_first(out, before_i ? std::initializer_list<const char*>{"p'", "p"} : std::initializer_list<const char*>{"p"}); return out; }
        if (s == "th") { push_first(out, before_i ? std::initializer_list<const char*>{"t'", "t"} : std::initializer_list<const char*>{"t"}); return out; }
        if (s == "kh") { push_first(out, before_i ? std::initializer_list<const char*>{"k'", "k"} : std::initializer_list<const char*>{"k"}); return out; }
        if (s == "bh") { push_first(out, before_i ? std::initializer_list<const char*>{"b'", "b"} : std::initializer_list<const char*>{"b"}); return out; }
        if (s == "dh") { push_first(out, before_i ? std::initializer_list<const char*>{"d'", "d"} : std::initializer_list<const char*>{"d"}); return out; }
        if (s == "gh") { push_first(out, before_i ? std::initializer_list<const char*>{"g'", "g"} : std::initializer_list<const char*>{"g"}); return out; }
        if (s == "nh") { push_first(out, {"J", "n"}); return out; }
        if (s == "lh") { push_first(out, {"4'", "4"}); return out; }
        if (s == "x") { push_first(out, {"h"}); return out; }

        int single = resolve_phone_id(s);
        if (single >= 0) out.push_back(single);
        return out;
    }

    const DaisyUnit* pick_closest(const std::vector<DaisyUnit>& units, double target_hz) const {
        if (units.empty()) return nullptr;
        const DaisyUnit* best = &units.front();
        double best_diff = std::fabs(std::log2(std::max(50.0, best->base_hz) / std::max(50.0, target_hz)));
        for (size_t i = 1; i < units.size(); ++i) {
            double diff = std::fabs(std::log2(std::max(50.0, units[i].base_hz) / std::max(50.0, target_hz)));
            if (diff < best_diff) {
                best_diff = diff;
                best = &units[i];
            }
        }
        return best;
    }

    std::shared_ptr<const WavSample> load_unit_pcm(const DaisyUnit& unit) const {
        {
            std::lock_guard<std::mutex> lock(cache_mutex);
            if (auto it = pcm_cache.find(unit.pcm_offset); it != pcm_cache.end()) {
                return it->second;
            }
        }
        if (unit.sample_count == 0 || unit.pcm_offset + static_cast<uint64_t>(unit.sample_count) * 2ULL > ddb_size) {
            return {};
        }
        std::vector<int16_t> raw(unit.sample_count);
        const size_t nbytes = raw.size() * sizeof(int16_t);
        bool ok = false;
#ifndef _WIN32
        if (ddb_fd >= 0) {
            size_t done = 0;
            while (done < nbytes) {
                ssize_t got = ::pread(ddb_fd, reinterpret_cast<uint8_t*>(raw.data()) + done,
                                      nbytes - done, static_cast<off_t>(unit.pcm_offset + done));
                if (got <= 0) break;
                done += static_cast<size_t>(got);
            }
            ok = (done == nbytes);
        }
#endif
        if (!ok) {
            std::ifstream f(ddb_path, std::ios::binary);
            if (!f) return {};
            f.seekg(static_cast<std::streamoff>(unit.pcm_offset), std::ios::beg);
            if (!f.read(reinterpret_cast<char*>(raw.data()), static_cast<std::streamsize>(nbytes))) {
                return {};
            }
        }
        auto sample = std::make_shared<WavSample>();
        sample->sample_rate = static_cast<int>(unit.sample_rate);
        sample->base_hz = unit.base_hz;
        sample->pcm.resize(unit.sample_count);
        for (size_t i = 0; i < unit.sample_count; ++i) {
            sample->pcm[i] = static_cast<float>(raw[i]) / 32768.0f;
        }
        {
            std::lock_guard<std::mutex> lock(cache_mutex);
            if (pcm_cache.size() >= 256 && !pcm_cache_order.empty()) {
                uint64_t oldest = pcm_cache_order.front();
                pcm_cache_order.pop_front();
                pcm_cache.erase(oldest);
            }
            auto [it, inserted] = pcm_cache.emplace(unit.pcm_offset, sample);
            if (inserted) pcm_cache_order.push_back(unit.pcm_offset);
        }
        return sample;
    }
};

#if VOCALOID_FAMILY == 6
struct OpenV6ModelSpec {
    std::string name;
    fs::path dir;
    std::string timbre_model;
    std::string pitch_model;
    std::string shared_timing;
    std::string shared_pitch;
    int np_idx = 0;
    int language_id = 0;
};
#endif

struct VoiceHandle {
    std::string bank_dir;
    std::string name;
    bool has_proprietary = false;
    bool has_open_wav = false;
    bool has_open_onnx = false;
    bool has_daisy_db = false;
    bool has_vqm = false;
    uint32_t voice_seed = 0;
    std::unordered_map<std::string, std::shared_ptr<const WavSample>> wav_samples;
    std::unique_ptr<DaisyDatabase> daisy;
#if VOCALOID_FAMILY == 6
    std::unique_ptr<openv6::V6LocalVoice> trainv6;
    int trainv6_language = 0;
    std::vector<OpenV6ModelSpec> openv6_specs;
    std::unordered_map<std::string, std::unique_ptr<openv6::V6LocalVoice>> openv6_voices;
#endif
#if VOCALOID_FAMILY == 7 && defined(HAVE_OPENV7_RS)
    Ov7Handle* openv7 = nullptr;
    ~VoiceHandle() {
        if (openv7) {
            ov7_voice_close(openv7);
            openv7 = nullptr;
        }
    }
#endif
};

uint32_t fnv1a(const std::string& text) {
    uint32_t h = 2166136261u;
    for (unsigned char c : text) {
        h ^= c;
        h *= 16777619u;
    }
    return h;
}

double estimate_base_hz(const std::vector<float>& pcm, int sr) {
    if (pcm.size() < 512 || sr <= 0) return 261.63;
    const size_t start = pcm.size() / 4;
    const size_t win = std::min<size_t>(2048, pcm.size() - start);
    if (win < 256) return 261.63;
    const size_t min_lag = std::max<size_t>(16, static_cast<size_t>(sr / 650));
    const size_t max_lag = std::min<size_t>(win / 2, static_cast<size_t>(sr / 75));
    double best_corr = -1e30;
    size_t best_lag = min_lag;
    for (size_t lag = min_lag; lag < max_lag; ++lag) {
        double corr = 0.0;
        for (size_t i = 0; i + lag < win; ++i) {
            corr += static_cast<double>(pcm[start + i]) * static_cast<double>(pcm[start + i + lag]);
        }
        if (corr > best_corr) {
            best_corr = corr;
            best_lag = lag;
        }
    }
    double hz = static_cast<double>(sr) / static_cast<double>(best_lag);
    return std::clamp(hz, 80.0, 600.0);
}

bool load_wav_file(const fs::path& path, WavSample& out) {
    std::ifstream f(path, std::ios::binary);
    if (!f) return false;
    std::vector<uint8_t> data((std::istreambuf_iterator<char>(f)), std::istreambuf_iterator<char>());
    if (data.size() < 44) return false;
    if (std::memcmp(data.data(), "RIFF", 4) != 0 || std::memcmp(data.data() + 8, "WAVE", 4) != 0) return false;

    auto u16 = [&](size_t o) -> uint16_t {
        return static_cast<uint16_t>(data[o] | (data[o + 1] << 8));
    };
    auto u32 = [&](size_t o) -> uint32_t {
        return static_cast<uint32_t>(data[o] | (data[o + 1] << 8) | (data[o + 2] << 16) | (data[o + 3] << 24));
    };

    uint16_t fmt = 0, channels = 1, bits = 16;
    uint32_t sr = 44100;
    size_t data_off = 0, data_len = 0;

    size_t pos = 12;
    while (pos + 8 <= data.size()) {
        uint32_t sz = u32(pos + 4);
        if (pos + 8 + sz > data.size()) sz = static_cast<uint32_t>(data.size() - pos - 8);
        if (std::memcmp(data.data() + pos, "fmt ", 4) == 0 && sz >= 16) {
            fmt = u16(pos + 8);
            channels = std::max<uint16_t>(1, u16(pos + 10));
            sr = u32(pos + 12);
            bits = u16(pos + 22);
        } else if (std::memcmp(data.data() + pos, "data", 4) == 0) {
            data_off = pos + 8;
            data_len = sz;
        }
        pos += 8 + sz + (sz & 1);
    }
    if (data_off == 0 || data_len == 0 || sr < 8000 || sr > 192000) return false;

    const size_t bytes_per_sample = bits / 8;
    if (bytes_per_sample == 0) return false;
    const size_t frame_bytes = bytes_per_sample * channels;
    const size_t frames = std::min<size_t>(data_len / frame_bytes, static_cast<size_t>(sr) * 8);
    if (frames < 64) return false;

    out.pcm.resize(frames);
    out.sample_rate = static_cast<int>(sr);

    for (size_t i = 0; i < frames; ++i) {
        size_t o = data_off + i * frame_bytes;
        float v = 0.0f;
        if (fmt == 3 && bits == 32 && o + 4 <= data.size()) {
            std::memcpy(&v, data.data() + o, 4);
        } else if (fmt == 1 && bits == 16 && o + 2 <= data.size()) {
            int16_t s = static_cast<int16_t>(u16(o));
            v = static_cast<float>(s) / 32768.0f;
        } else if (fmt == 1 && bits == 24 && o + 3 <= data.size()) {
            int32_t s = static_cast<int32_t>(data[o] | (data[o + 1] << 8) | (data[o + 2] << 16));
            if (s & 0x800000) s |= ~0xFFFFFF;
            v = static_cast<float>(s) / 8388608.0f;
        } else if (fmt == 1 && bits == 8 && o + 1 <= data.size()) {
            v = (static_cast<float>(data[o]) - 128.0f) / 128.0f;
        }
        out.pcm[i] = std::isfinite(v) ? std::clamp(v, -1.0f, 1.0f) : 0.0f;
    }

    out.base_hz = estimate_base_hz(out.pcm, out.sample_rate);
    return true;
}

// ── Minimal, self-contained JSON parser for RenderScore ───────────────────────

struct JsonValue {
    enum Type { Null, Bool, Number, String, Array, Object } type = Null;
    double num = 0.0;
    std::string str;
    std::vector<JsonValue> arr;
    std::unordered_map<std::string, JsonValue> obj;

    const JsonValue* get(const std::string& key) const {
        if (type != Object) return nullptr;
        auto it = obj.find(key);
        return it == obj.end() ? nullptr : &it->second;
    }
    double as_double(double def = 0.0) const { return type == Number ? num : def; }
    std::string as_string(const std::string& def = "") const { return type == String ? str : def; }
};

class JsonParser {
public:
    explicit JsonParser(const std::string& s) : src_(s) {}

    bool parse(JsonValue& out) {
        skip_ws();
        if (!parse_value(out)) return false;
        skip_ws();
        return pos_ == src_.size();
    }

private:
    const std::string src_;
    size_t pos_ = 0;

    void skip_ws() {
        while (pos_ < src_.size() && (src_[pos_] == ' ' || src_[pos_] == '\t' || src_[pos_] == '\r' || src_[pos_] == '\n')) {
            ++pos_;
        }
    }

    bool parse_value(JsonValue& out) {
        skip_ws();
        if (pos_ >= src_.size()) return false;
        char c = src_[pos_];
        if (c == '{') return parse_object(out);
        if (c == '[') return parse_array(out);
        if (c == '"') {
            out.type = JsonValue::String;
            return parse_string(out.str);
        }
        if (c == 't' && src_.compare(pos_, 4, "true") == 0) {
            pos_ += 4;
            out.type = JsonValue::Bool;
            out.num = 1.0;
            return true;
        }
        if (c == 'f' && src_.compare(pos_, 5, "false") == 0) {
            pos_ += 5;
            out.type = JsonValue::Bool;
            out.num = 0.0;
            return true;
        }
        if (c == 'n' && src_.compare(pos_, 4, "null") == 0) {
            pos_ += 4;
            out.type = JsonValue::Null;
            return true;
        }
        return parse_number(out);
    }

    bool parse_object(JsonValue& out) {
        out.type = JsonValue::Object;
        ++pos_; // '{'
        skip_ws();
        if (pos_ < src_.size() && src_[pos_] == '}') {
            ++pos_;
            return true;
        }
        while (pos_ < src_.size()) {
            skip_ws();
            if (pos_ >= src_.size() || src_[pos_] != '"') return false;
            std::string key;
            if (!parse_string(key)) return false;
            skip_ws();
            if (pos_ >= src_.size() || src_[pos_] != ':') return false;
            ++pos_;
            JsonValue val;
            if (!parse_value(val)) return false;
            out.obj.emplace(std::move(key), std::move(val));
            skip_ws();
            if (pos_ < src_.size() && src_[pos_] == ',') {
                ++pos_;
                continue;
            }
            if (pos_ < src_.size() && src_[pos_] == '}') {
                ++pos_;
                return true;
            }
            return false;
        }
        return false;
    }

    bool parse_array(JsonValue& out) {
        out.type = JsonValue::Array;
        ++pos_; // '['
        skip_ws();
        if (pos_ < src_.size() && src_[pos_] == ']') {
            ++pos_;
            return true;
        }
        while (pos_ < src_.size()) {
            JsonValue elem;
            if (!parse_value(elem)) return false;
            out.arr.push_back(std::move(elem));
            skip_ws();
            if (pos_ < src_.size() && src_[pos_] == ',') {
                ++pos_;
                continue;
            }
            if (pos_ < src_.size() && src_[pos_] == ']') {
                ++pos_;
                return true;
            }
            return false;
        }
        return false;
    }

    bool parse_string(std::string& out) {
        out.clear();
        ++pos_; // '"'
        while (pos_ < src_.size()) {
            char c = src_[pos_++];
            if (c == '"') return true;
            if (c == '\\') {
                if (pos_ >= src_.size()) return false;
                char e = src_[pos_++];
                switch (e) {
                    case '"': out.push_back('"'); break;
                    case '\\': out.push_back('\\'); break;
                    case '/': out.push_back('/'); break;
                    case 'b': out.push_back('\b'); break;
                    case 'f': out.push_back('\f'); break;
                    case 'n': out.push_back('\n'); break;
                    case 'r': out.push_back('\r'); break;
                    case 't': out.push_back('\t'); break;
                    case 'u': {
                        if (pos_ + 4 > src_.size()) return false;
                        unsigned int code = 0;
                        for (int i = 0; i < 4; ++i) {
                            char h = src_[pos_++];
                            code <<= 4;
                            if (h >= '0' && h <= '9') code |= static_cast<unsigned int>(h - '0');
                            else if (h >= 'a' && h <= 'f') code |= static_cast<unsigned int>(h - 'a' + 10);
                            else if (h >= 'A' && h <= 'F') code |= static_cast<unsigned int>(h - 'A' + 10);
                            else return false;
                        }
                        if (code < 0x80) {
                            out.push_back(static_cast<char>(code));
                        } else if (code < 0x800) {
                            out.push_back(static_cast<char>(0xC0 | (code >> 6)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        } else {
                            out.push_back(static_cast<char>(0xE0 | (code >> 12)));
                            out.push_back(static_cast<char>(0x80 | ((code >> 6) & 0x3F)));
                            out.push_back(static_cast<char>(0x80 | (code & 0x3F)));
                        }
                        break;
                    }
                    default: out.push_back(e); break;
                }
            } else {
                out.push_back(c);
            }
        }
        return false;
    }

    bool parse_number(JsonValue& out) {
        size_t start = pos_;
        if (pos_ < src_.size() && src_[pos_] == '-') ++pos_;
        bool digits = false;
        while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') {
            digits = true;
            ++pos_;
        }
        if (pos_ < src_.size() && src_[pos_] == '.') {
            ++pos_;
            while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') {
                digits = true;
                ++pos_;
            }
        }
        if (!digits) return false;
        if (pos_ < src_.size() && (src_[pos_] == 'e' || src_[pos_] == 'E')) {
            ++pos_;
            if (pos_ < src_.size() && (src_[pos_] == '+' || src_[pos_] == '-')) ++pos_;
            while (pos_ < src_.size() && src_[pos_] >= '0' && src_[pos_] <= '9') ++pos_;
        }
        char* end_ptr = nullptr;
        out.num = std::strtod(src_.c_str() + start, &end_ptr);
        out.type = JsonValue::Number;
        return end_ptr == src_.c_str() + pos_ && std::isfinite(out.num);
    }
};

// ── Formant-Glottal Singing Voice Synthesizer ────────────────────────────────

struct FormantSpec {
    double f[5];
    double bw[5];
    double gain[5];
    double noise_mix;
    double noise_hp_hz;
    bool voiced;
};

FormantSpec formant_for_token(const std::string& raw) {
    std::string t(vocaloid_phones::strip_language_prefix(raw));
    std::string low = to_lower(trim(t));

    // Vowels (Japanese/English/Spanish/Portuguese/Mandarin/Korean X-SAMPA & ARPAbet)
    if (low == "a" || low == "aa" || low == "ae" || low == "ah" || low == "ax" || low == "a:" || low == "v" && t == "V" || t == "{" || low == "ai" || low == "au" || t == "Q") {
        return {{780, 1250, 2650, 3550, 4400}, {85, 110, 140, 180, 240}, {1.00, 0.72, 0.36, 0.22, 0.12}, 0.03, 2400, true};
    }
    if (low == "i" || low == "iy" || low == "ih" || low == "ii" || low == "i\\" || low == "i`" || t == "I") {
        return {{300, 2350, 3150, 3850, 4600}, {65, 100, 150, 200, 260}, {0.95, 0.58, 0.42, 0.24, 0.14}, 0.03, 2800, true};
    }
    if ((low == "m" && t == "M") || low == "eu") {
        // Japanese /M/ or Korean /eu/ (unrounded close back u)
        return {{340, 1150, 2450, 3450, 4250}, {75, 105, 145, 190, 240}, {0.96, 0.48, 0.26, 0.16, 0.09}, 0.03, 2200, true};
    }
    if (low == "u" || low == "uw" || low == "uh" || low == "y" || t == "U") {
        return {{320, 880, 2350, 3400, 4200}, {70, 95, 140, 190, 240}, {1.00, 0.44, 0.22, 0.14, 0.08}, 0.03, 2000, true};
    }
    if (low == "e" || low == "eh" || low == "ey" || low == "e:" || low == "ei" || low == "7" || low == "@" || low == "@r" || low == "3" || low == "er" || low == "eo") {
        return {{510, 1950, 2750, 3650, 4450}, {75, 105, 145, 190, 250}, {0.98, 0.68, 0.38, 0.22, 0.12}, 0.03, 2500, true};
    }
    if (low == "o" || low == "ao" || low == "ow" || low == "oy" || low == "ou" || low == "@u" || low == "oi") {
        return {{480, 920, 2500, 3450, 4300}, {80, 100, 140, 185, 240}, {1.00, 0.56, 0.25, 0.16, 0.09}, 0.03, 2100, true};
    }
    // Nasals & liquids
    if (t == "N\\" || t == "N" || low == "n" || low == "m" || low == "m'" || low == "ng" || low == "ny" || t == "J") {
        return {{280, 1150, 2300, 3300, 4100}, {90, 140, 180, 220, 260}, {0.82, 0.28, 0.18, 0.10, 0.06}, 0.02, 2000, true};
    }
    if (low == "4" || low == "4'" || low == "r" || low == "rr" || low == "l" || low == "j" || low == "jj" || low == "w") {
        return {{380, 1450, 2400, 3450, 4250}, {85, 120, 160, 200, 250}, {0.85, 0.45, 0.28, 0.15, 0.08}, 0.04, 2300, true};
    }
    // Unvoiced fricatives / affricates / stops
    if (low == "s" || low == "sh" || t == "S" || low == "s`" || low == "s\\" || low == "ts" || low == "ts`" || low == "ts\\" || low == "ts_h" || low == "ch" || t == "tS") {
        return {{400, 1800, 3600, 5200, 6800}, {200, 350, 550, 700, 900}, {0.05, 0.12, 0.45, 0.80, 0.65}, 0.92, 3600, false};
    }
    if (low == "h" || low == "hh" || t == "C" || low == "f" || low == "p\\" || low == "th" || t == "T" || low == "x" || low == "br") {
        return {{500, 1500, 2800, 4200, 5600}, {250, 350, 450, 600, 800}, {0.10, 0.25, 0.45, 0.50, 0.35}, 0.85, 2200, false};
    }
    if (low == "k" || low == "k'" || low == "k_h" || low == "t" || low == "t_h" || low == "p" || low == "p'" || low == "p_h" || low == "cl") {
        return {{450, 1600, 2900, 4100, 5400}, {220, 320, 450, 600, 750}, {0.15, 0.35, 0.45, 0.40, 0.25}, 0.78, 2500, false};
    }
    // Voiced consonants
    if (low == "g" || low == "g'" || low == "gh" || low == "d" || low == "dh" || t == "D" || low == "b" || low == "b'" || low == "bh" || low == "z" || low == "z`" || low == "dz" || t == "dZ" || low == "v") {
        return {{320, 1350, 2550, 3550, 4400}, {110, 160, 220, 280, 340}, {0.65, 0.32, 0.22, 0.15, 0.10}, 0.22, 2600, true};
    }
    // Default warm singing vowel 'a'
    return {{720, 1280, 2620, 3520, 4350}, {85, 110, 140, 180, 240}, {1.00, 0.68, 0.35, 0.20, 0.11}, 0.03, 2400, true};
}

struct BiquadResonator {
    double b0 = 0, a1 = 0, a2 = 0;
    double y1 = 0, y2 = 0;

    void set(double freq, double bw, double sr) {
        freq = std::clamp(freq, 80.0, sr * 0.45);
        bw = std::clamp(bw, 30.0, sr * 0.35);
        double r = std::exp(-kPi * bw / sr);
        a1 = -2.0 * r * std::cos(kTwoPi * freq / sr);
        a2 = r * r;
        b0 = (1.0 - r) * std::sqrt(std::max(1e-6, 1.0 - 2.0 * r * std::cos(2.0 * kTwoPi * freq / sr) + r * r));
    }

    inline double process(double x) {
        double y = b0 * x - a1 * y1 - a2 * y2;
        y2 = y1;
        y1 = y;
        return y;
    }
};

struct RenderNote {
    double start_sec = 0.0;
    double duration_sec = 0.25;
    double midi_tone = 60.0;
    std::string lyric;
    std::string phoneme;
    std::string language;
};

struct RenderScore {
    int sample_rate = 44100;
    std::string speaker;
    std::vector<RenderNote> notes;
    std::vector<double> pitch_curve;   // 5 ms grid in MIDI semitones (optional)
    std::vector<double> breathiness;   // 5 ms grid [-1, 1]
    std::vector<double> gender;        // 5 ms grid [-1, 1]
    std::vector<double> tension;       // 5 ms grid [-1, 1]
    std::vector<double> voicing;       // 5 ms grid [0, 1]
    std::vector<double> tone_shift;    // 5 ms grid [-400, 400] cents
};

std::vector<std::string> split_phones(const std::string& raw) {
    return vocaloid_phones::split(raw);
}

const WavSample* find_wav_sample(const VoiceHandle& h, const RenderNote& note, const std::vector<std::string>& phones) {
    if (h.wav_samples.empty()) return nullptr;
    std::vector<std::string> keys;
    keys.push_back(to_lower(trim(note.lyric)));
    keys.push_back(to_lower(trim(note.phoneme)));
    if (phones.size() == 1) keys.push_back(to_lower(phones.front()));
    for (const auto& k : keys) {
        if (k.empty()) continue;
        auto it = h.wav_samples.find(k);
        if (it != h.wav_samples.end()) return it->second.get();
    }
    return nullptr;
}

double sample_curve(const std::vector<double>& curve, double time_sec, double fallback) {
    if (curve.empty()) return fallback;
    double idx = time_sec / 0.005;
    if (idx <= 0.0) return curve.front();
    size_t lo = static_cast<size_t>(idx);
    if (lo + 1 >= curve.size()) return curve.back();
    double t = idx - static_cast<double>(lo);
    return curve[lo] * (1.0 - t) + curve[lo + 1] * t;
}

void render_wav_note(const WavSample& sample, const RenderNote& note, const RenderScore& score,
                     std::vector<float>& mix, int sr) {
    size_t start_idx = static_cast<size_t>(std::max(0.0, note.start_sec) * sr);
    size_t end_idx = static_cast<size_t>(std::max(0.0, note.start_sec + note.duration_sec) * sr);
    end_idx = std::min(end_idx, mix.size());
    if (end_idx <= start_idx || sample.pcm.size() < 32) return;

    const size_t n_samples = end_idx - start_idx;
    const size_t loop_start = sample.pcm.size() / 4;
    const size_t loop_end = std::min(sample.pcm.size() - 1,
        std::max(loop_start + 1, (sample.pcm.size() * 3) / 4));
    const double loop_len = static_cast<double>(loop_end - loop_start);
    const double sr_ratio = static_cast<double>(sample.sample_rate) / static_cast<double>(sr);

    double read_pos = 0.0;
    const double xfade_len = std::min(loop_len * 0.2, 0.012 * sample.sample_rate);
    for (size_t i = 0; i < n_samples; ++i) {
        double t_global = static_cast<double>(start_idx + i) / static_cast<double>(sr);
        double midi = sample_curve(score.pitch_curve, t_global, note.midi_tone);
        double target_hz = 440.0 * std::pow(2.0, (midi - 69.0) / 12.0);
        double step = std::clamp((target_hz / std::max(60.0, sample.base_hz)) * sr_ratio, 0.25, 4.0);

        auto read_interp = [&](double pos) -> float {
            pos = std::clamp(pos, 0.0, static_cast<double>(sample.pcm.size() - 1));
            size_t p0 = static_cast<size_t>(pos);
            double frac = pos - static_cast<double>(p0);
            return static_cast<float>(sample.pcm[p0] * (1.0 - frac) + sample.pcm[std::min(p0 + 1, sample.pcm.size() - 1)] * frac);
        };

        if (read_pos + 1.0 >= static_cast<double>(sample.pcm.size())) {
            read_pos = static_cast<double>(loop_start) + std::fmod(read_pos - static_cast<double>(loop_start), loop_len);
        }
        float s = read_interp(read_pos);
        // Smooth Hann crossfade near loop boundary to prevent clicks on sustained open-WAV notes.
        if (xfade_len > 4.0 && read_pos >= static_cast<double>(loop_end) - xfade_len && read_pos < static_cast<double>(loop_end)) {
            double alpha = (read_pos - (static_cast<double>(loop_end) - xfade_len)) / xfade_len;
            double w = 0.5 - 0.5 * std::cos(kPi * std::clamp(alpha, 0.0, 1.0));
            float s_wrap = read_interp(read_pos - loop_len);
            s = static_cast<float>(s * (1.0 - w) + s_wrap * w);
        }

        double u = static_cast<double>(i) / static_cast<double>(n_samples);
        double attack = std::min(1.0, static_cast<double>(i) / (0.015 * sr));
        double release = std::min(1.0, static_cast<double>(n_samples - 1 - i) / (0.025 * sr));
        double env = attack * release;

        mix[start_idx + i] += static_cast<float>(s * env * 0.85);
        read_pos += step;
        if (read_pos >= static_cast<double>(loop_end) && u < 0.88) {
            read_pos -= loop_len;
        }
    }
}

void mix_daisy_slice(const WavSample& sample, size_t dst_start, size_t dst_len,
                     const RenderNote& note, const RenderScore& score,
                     bool loop_sustain, bool pitch_track,
                     std::vector<float>& mix, int sr) {
    if (dst_len == 0 || dst_start >= mix.size() || sample.pcm.size() < 32) return;
    size_t n_samples = std::min(dst_len, mix.size() - dst_start);
    const size_t loop_start = sample.pcm.size() / 4;
    const size_t loop_end = std::min(sample.pcm.size() - 1,
        std::max(loop_start + 1, (sample.pcm.size() * 3) / 4));
    const double loop_len = static_cast<double>(loop_end - loop_start);
    const double sr_ratio = static_cast<double>(sample.sample_rate) / static_cast<double>(sr);
    const double xfade_len = std::min(loop_len * 0.22, 0.012 * sample.sample_rate);
    const double attack_len = std::max(1.0, std::min(0.010 * sr, static_cast<double>(n_samples) * 0.25));
    const double release_len = std::max(1.0, std::min(0.016 * sr, static_cast<double>(n_samples) * 0.30));

    auto read_interp = [&](double pos) -> float {
        pos = std::clamp(pos, 0.0, static_cast<double>(sample.pcm.size() - 1));
        size_t p0 = static_cast<size_t>(pos);
        double frac = pos - static_cast<double>(p0);
        return static_cast<float>(sample.pcm[p0] * (1.0 - frac) + sample.pcm[std::min(p0 + 1, sample.pcm.size() - 1)] * frac);
    };

    if (pitch_track && sample.base_hz >= 55.0 && sample.base_hz <= 1100.0 && sample.pcm.size() >= 64) {
        // Formant-preserving Hann-windowed TD-PSOLA (keeps vocal timbre locked to gender/formant_ratio
        // while transposing pitch cleanly to target_hz, matching DSE/Daisy KeepTimbre synthesis).
        const double t0_src = std::clamp(static_cast<double>(sample.sample_rate) / sample.base_hz, 24.0, 1200.0);
        const double win_half_src = t0_src;
        thread_local std::vector<float> buf;
        thread_local std::vector<float> norm;
        buf.assign(n_samples, 0.0f);
        norm.assign(n_samples, 0.0f);

        double out_pos = 0.0;
        double src_pos = std::min(win_half_src, static_cast<double>(sample.pcm.size() - 1) * 0.5);
        while (out_pos < static_cast<double>(n_samples)) {
            const size_t center_out = static_cast<size_t>(out_pos);
            const double t_local = out_pos / static_cast<double>(sr);
            const double t_global = static_cast<double>(dst_start + center_out) / static_cast<double>(sr);
            double midi = sample_curve(score.pitch_curve, t_global, note.midi_tone);
            if (score.pitch_curve.empty() && loop_sustain && note.duration_sec > 0.28 && t_local > 0.18) {
                double vib_depth = std::min(1.0, (t_local - 0.18) / 0.22) * 0.14;
                midi += vib_depth * std::sin(kTwoPi * 5.4 * t_local);
            }
            const double tone_shift = std::clamp(sample_curve(score.tone_shift, t_global, 0.0), -400.0, 400.0);
            const double gender = std::clamp(sample_curve(score.gender, t_global, 0.0), -1.0, 1.0);
            midi += tone_shift / 100.0;

            const double target_hz = std::clamp(440.0 * std::pow(2.0, (midi - 69.0) / 12.0), 55.0, 1400.0);
            const double t_target = std::clamp(static_cast<double>(sr) / target_hz, 24.0, 1600.0);
            const double formant_ratio = std::clamp(std::pow(2.0, -gender * 0.16) * sr_ratio, 0.55, 1.85);
            const int half_out = std::clamp(static_cast<int>(std::round(win_half_src / formant_ratio)), 16, 1600);
            const double denom = static_cast<double>(half_out);

            for (int k = -half_out; k <= half_out; ++k) {
                int oi = static_cast<int>(center_out) + k;
                if (oi < 0 || oi >= static_cast<int>(n_samples)) continue;
                double sp = src_pos + static_cast<double>(k) * formant_ratio;
                if (sp < 0.0 || sp >= static_cast<double>(sample.pcm.size() - 1)) continue;
                double w = 0.5 * (1.0 + std::cos(kPi * static_cast<double>(k) / denom));
                buf[static_cast<size_t>(oi)] += static_cast<float>(read_interp(sp) * w);
                norm[static_cast<size_t>(oi)] += static_cast<float>(w);
            }

            out_pos += t_target;
            if (loop_sustain) {
                src_pos += t_target * sr_ratio;
                if (loop_len > 1.0 && src_pos >= static_cast<double>(loop_end)) {
                    src_pos = static_cast<double>(loop_start) + std::fmod(src_pos - static_cast<double>(loop_start), loop_len);
                }
            } else {
                double frac = out_pos / static_cast<double>(std::max<size_t>(1, n_samples));
                src_pos = frac * static_cast<double>(sample.pcm.size() - 1);
                if (src_pos >= static_cast<double>(sample.pcm.size() - 1)) break;
            }
        }

        uint32_t rng = 0x9E3779B9u ^ static_cast<uint32_t>(dst_start);
        auto next_noise = [&]() -> double {
            rng ^= rng << 13;
            rng ^= rng >> 17;
            rng ^= rng << 5;
            return (static_cast<double>(rng) / 4294967295.0) * 2.0 - 1.0;
        };
        float prev_s = 0.0f;
        double hp_state = 0.0;
        for (size_t i = 0; i < n_samples; ++i) {
            float s = norm[i] > 1e-4f ? (buf[i] / norm[i]) : 0.0f;
            const double t_global = static_cast<double>(dst_start + i) / static_cast<double>(sr);
            const double tension = std::clamp(sample_curve(score.tension, t_global, 0.0), -1.0, 1.0);
            const double breath = std::clamp(sample_curve(score.breathiness, t_global, 0.0), -1.0, 1.0);
            const double voicing = std::clamp(sample_curve(score.voicing, t_global, 1.0), 0.0, 1.0);

            float tilted = s + static_cast<float>(tension * 0.18) * (s - prev_s);
            prev_s = s;
            double air = std::max(0.0, breath) * 0.08 + (1.0 - voicing) * 0.06;
            if (air > 1e-4) {
                double wn = next_noise();
                double hp = wn - 0.85 * hp_state;
                hp_state = wn;
                tilted += static_cast<float>(hp * air * std::min(1.0f, std::fabs(s) * 2.5f + 0.08f));
            }
            const double attack = std::min(1.0, static_cast<double>(i) / attack_len);
            const double release = std::min(1.0, static_cast<double>(n_samples - 1 - i) / release_len);
            const double env = attack * release * (0.25 + 0.75 * voicing);
            mix[dst_start + i] += static_cast<float>(tilted * env * 0.90);
        }
        return;
    }

    double read_pos = 0.0;
    double step_fallback = loop_sustain
        ? sr_ratio
        : std::clamp(static_cast<double>(sample.pcm.size() - 1) / static_cast<double>(std::max<size_t>(1, n_samples)), 0.35, 2.5);

    for (size_t i = 0; i < n_samples; ++i) {
        double t_global = static_cast<double>(dst_start + i) / static_cast<double>(sr);
        double midi = sample_curve(score.pitch_curve, t_global, note.midi_tone);
        double tone_shift = std::clamp(sample_curve(score.tone_shift, t_global, 0.0), -400.0, 400.0);
        double gender = std::clamp(sample_curve(score.gender, t_global, 0.0), -1.0, 1.0);
        double voicing = std::clamp(sample_curve(score.voicing, t_global, 1.0), 0.0, 1.0);
        midi += tone_shift / 100.0;

        double step = step_fallback;
        if (pitch_track) {
            double target_hz = 440.0 * std::pow(2.0, (midi - 69.0) / 12.0);
            double gender_ratio = std::pow(2.0, -gender * 0.14);
            step = std::clamp((target_hz / std::max(55.0, sample.base_hz)) * gender_ratio * sr_ratio, 0.25, 4.0);
        }

        if (loop_sustain && read_pos + 1.0 >= static_cast<double>(sample.pcm.size())) {
            read_pos = static_cast<double>(loop_start) + std::fmod(read_pos - static_cast<double>(loop_start), loop_len);
        } else if (!loop_sustain && read_pos >= static_cast<double>(sample.pcm.size() - 1)) {
            break;
        }

        float s = read_interp(read_pos);
        if (loop_sustain && xfade_len > 4.0 && read_pos >= static_cast<double>(loop_end) - xfade_len && read_pos < static_cast<double>(loop_end)) {
            double alpha = (read_pos - (static_cast<double>(loop_end) - xfade_len)) / xfade_len;
            double w = 0.5 - 0.5 * std::cos(kPi * std::clamp(alpha, 0.0, 1.0));
            float s_wrap = read_interp(read_pos - loop_len);
            s = static_cast<float>(s * (1.0 - w) + s_wrap * w);
        }

        double attack = std::min(1.0, static_cast<double>(i) / attack_len);
        double release = std::min(1.0, static_cast<double>(n_samples - 1 - i) / release_len);
        double env = attack * release * (0.25 + 0.75 * voicing);
        mix[dst_start + i] += static_cast<float>(s * env * 0.90);

        read_pos += step;
        double u = static_cast<double>(i) / static_cast<double>(n_samples);
        if (loop_sustain && read_pos >= static_cast<double>(loop_end) && u < 0.92) {
            read_pos -= loop_len;
        }
    }
}

bool render_daisy_note(const DaisyDatabase& db, const RenderNote& note, const RenderScore& score,
                       const std::vector<std::string>& phones, int prev_phone_id, int& out_last_phone_id,
                       std::vector<float>& mix, int sr) {
    size_t start_idx = static_cast<size_t>(std::max(0.0, note.start_sec) * sr);
    size_t end_idx = static_cast<size_t>(std::max(0.0, note.start_sec + note.duration_sec) * sr);
    end_idx = std::min(end_idx, mix.size());
    if (end_idx <= start_idx) return true;

    std::vector<int> ids;
    for (size_t i = 0; i < phones.size(); ++i) {
        const std::string& next_tok = (i + 1 < phones.size()) ? phones[i + 1] : std::string();
        auto expanded = db.expand_phone_ids(phones[i], next_tok);
        ids.insert(ids.end(), expanded.begin(), expanded.end());
    }
    if (ids.empty()) {
        auto expanded = db.expand_phone_ids(note.lyric, "");
        ids.insert(ids.end(), expanded.begin(), expanded.end());
    }
    if (ids.empty()) return false;

    auto is_daisy_vowel = [&](int id) -> bool {
        if (id < 0 || static_cast<size_t>(id) >= db.phonemes.size()) return false;
        const std::string& p = db.phonemes[static_cast<size_t>(id)];
        return p == "a" || p == "i" || p == "M" || p == "e" || p == "o" || p == "N\\"
            || vocaloid_phones::is_english_vowel(p);
    };

    const double target_hz = 440.0 * std::pow(2.0, (note.midi_tone - 69.0) / 12.0);
    const int sil_id = db.resolve_phone_id("Sil");
    const size_t total_len = end_idx - start_idx;
    size_t nucleus = ids.size() - 1;
    size_t offglide = ids.size(); // sentinel: no diphthong offglide
    if (note.language == "en" || ids.size() > 1) {
        std::vector<size_t> vowel_positions;
        for (size_t i = 0; i < ids.size(); ++i) {
            if (is_daisy_vowel(ids[i])) vowel_positions.push_back(i);
        }
        if (!vowel_positions.empty()) {
            nucleus = vowel_positions.back();
            // Detect expanded diphthong pair (two consecutive vowels near end of syllable).
            if (vowel_positions.size() >= 2 && vowel_positions[vowel_positions.size() - 1] == vowel_positions[vowel_positions.size() - 2] + 1) {
                nucleus = vowel_positions[vowel_positions.size() - 2];
                offglide = vowel_positions[vowel_positions.size() - 1];
            }
        }
    }
    const size_t last_vowel_idx = (offglide < ids.size()) ? offglide : nucleus;
    const int vowel_id = ids[nucleus];
    out_last_phone_id = ids.back();
    size_t coda_count = ids.size() - last_vowel_idx - 1;
    size_t coda_length = coda_count == 0 ? 0
        : std::min<size_t>(total_len / 4, static_cast<size_t>(0.09 * sr));
    size_t sustain_end = end_idx - coda_length;

    // 1. Render diphone transitions (prev -> first, and consonant(s) -> vowel).
    size_t cursor = start_idx;
    size_t max_onset = std::min<size_t>(total_len / 3, static_cast<size_t>(0.085 * sr));
    bool rendered_any = false;
    int prev = prev_phone_id >= 0 ? prev_phone_id : (sil_id >= 0 ? sil_id : ids.front());

    auto consonant_nominal_sec = [&](int pid) -> double {
        if (pid < 0 || static_cast<size_t>(pid) >= db.phonemes.size()) return 0.055;
        const std::string& p = db.phonemes[static_cast<size_t>(pid)];
        if (p == "s" || p == "S" || p == "h" || p == "C" || p == "p\\" || p == "z" || p == "Z" || p == "f" || p == "T") return 0.072;
        if (p == "k" || p == "k'" || p == "t" || p == "t'" || p == "p" || p == "p'" || p == "d" || p == "d'" || p == "b" || p == "b'" || p == "g" || p == "g'" || p == "tS" || p == "ts" || p == "dZ" || p == "dz") return 0.045;
        return 0.055;
    };

    for (size_t k = 0; k <= nucleus; ++k) {
        int cur = ids[k];
        auto ait = db.articulations.find(DaisyDatabase::pair_key(static_cast<uint32_t>(prev), static_cast<uint32_t>(cur)));
        if (ait == db.articulations.end() && sil_id >= 0 && prev != sil_id) {
            ait = db.articulations.find(DaisyDatabase::pair_key(static_cast<uint32_t>(sil_id), static_cast<uint32_t>(cur)));
        }
        if (ait != db.articulations.end()) {
            if (const DaisyUnit* u = db.pick_closest(ait->second, target_hz)) {
                if (auto pcm = db.load_unit_pcm(*u)) {
                    size_t nominal = static_cast<size_t>(consonant_nominal_sec(cur) * sr);
                    size_t seg_len = (k < nucleus)
                        ? std::min<size_t>(std::min(nominal, max_onset / std::max<size_t>(1, nucleus)), pcm->pcm.size())
                        : std::min<size_t>(std::min<size_t>(total_len / 2, static_cast<size_t>(0.090 * sr)), pcm->pcm.size());
                    if (seg_len > 0 && cursor < sustain_end) {
                        mix_daisy_slice(*pcm, cursor, std::min(seg_len, sustain_end - cursor), note, score,
                                        /*loop_sustain=*/false, /*pitch_track=*/(k == nucleus), mix, sr);
                        rendered_any = true;
                        if (k < nucleus) {
                            cursor = std::min(sustain_end, cursor + (seg_len * 3) / 4);
                        }
                    }
                }
            }
        }
        prev = cur;
    }

    // 2. Render sustained stationary vowel/sonorant nucleus (and optional diphthong offglide) with pitch tracking.
    size_t sustain_start = std::min(cursor, sustain_end);
    size_t sustain_len = sustain_end > sustain_start ? (sustain_end - sustain_start) : 0;
    size_t primary_end = (offglide < ids.size() && sustain_len > 64)
        ? (sustain_start + (sustain_len * 72) / 100)
        : sustain_end;

    auto sit = db.stationary.find(static_cast<uint32_t>(vowel_id));
    if (sit != db.stationary.end()) {
        if (const DaisyUnit* u = db.pick_closest(sit->second, target_hz)) {
            if (auto pcm = db.load_unit_pcm(*u)) {
                if (sustain_start < primary_end) {
                    mix_daisy_slice(*pcm, sustain_start, primary_end - sustain_start, note, score,
                                    /*loop_sustain=*/true, /*pitch_track=*/true, mix, sr);
                    rendered_any = true;
                }
            }
        }
    } else if (!rendered_any) {
        // Fallback: if phoneme has no stationary unit (e.g. standalone consonant), try Sil->phone articulation.
        if (sil_id >= 0) {
            auto ait = db.articulations.find(DaisyDatabase::pair_key(static_cast<uint32_t>(sil_id), static_cast<uint32_t>(vowel_id)));
            if (ait != db.articulations.end()) {
                if (const DaisyUnit* u = db.pick_closest(ait->second, target_hz)) {
                    if (auto pcm = db.load_unit_pcm(*u)) {
                        mix_daisy_slice(*pcm, start_idx, sustain_end - start_idx, note, score, false, false, mix, sr);
                        rendered_any = true;
                    }
                }
            }
        }
    }

    // Render diphthong offglide vowel smoothly if present.
    if (offglide < ids.size() && primary_end < sustain_end) {
        int off_id = ids[offglide];
        auto v2v = db.articulations.find(DaisyDatabase::pair_key(static_cast<uint32_t>(vowel_id), static_cast<uint32_t>(off_id)));
        if (v2v != db.articulations.end()) {
            if (const DaisyUnit* u = db.pick_closest(v2v->second, target_hz)) {
                if (auto pcm = db.load_unit_pcm(*u)) {
                    size_t trans_len = std::min<size_t>(sustain_end - primary_end, std::min<size_t>(pcm->pcm.size(), static_cast<size_t>(0.055 * sr)));
                    if (trans_len > 0) {
                        mix_daisy_slice(*pcm, primary_end, trans_len, note, score, false, true, mix, sr);
                        rendered_any = true;
                    }
                }
            }
        }
        auto sit2 = db.stationary.find(static_cast<uint32_t>(off_id));
        if (sit2 != db.stationary.end()) {
            if (const DaisyUnit* u = db.pick_closest(sit2->second, target_hz)) {
                if (auto pcm = db.load_unit_pcm(*u)) {
                    mix_daisy_slice(*pcm, primary_end, sustain_end - primary_end, note, score, true, true, mix, sr);
                    rendered_any = true;
                }
            }
        }
    }

    // 英语闭音节的韵尾在持续元音结束后使用原始音库的过渡音。
    for (size_t k = 0; k < coda_count; ++k) {
        int from = ids[last_vowel_idx + k];
        int to = ids[last_vowel_idx + k + 1];
        auto articulation = db.articulations.find(DaisyDatabase::pair_key(from, to));
        if (articulation == db.articulations.end() && sil_id >= 0) {
            articulation = db.articulations.find(DaisyDatabase::pair_key(sil_id, to));
        }
        if (articulation == db.articulations.end()) continue;
        if (const DaisyUnit* unit = db.pick_closest(articulation->second, target_hz)) {
            if (auto pcm = db.load_unit_pcm(*unit)) {
                size_t start = sustain_end + coda_length * k / coda_count;
                size_t end = sustain_end + coda_length * (k + 1) / coda_count;
                if (start < end) {
                    mix_daisy_slice(*pcm, start, end - start, note, score, false, false, mix, sr);
                    rendered_any = true;
                }
            }
        }
    }

    return rendered_any;
}

void render_formant_note(const VoiceHandle& h, const RenderNote& note, const RenderScore& score,
                         const std::vector<std::string>& phones, std::vector<float>& mix, int sr) {
    size_t start_idx = static_cast<size_t>(std::max(0.0, note.start_sec) * sr);
    size_t end_idx = static_cast<size_t>(std::max(0.0, note.start_sec + note.duration_sec) * sr);
    end_idx = std::min(end_idx, mix.size());
    if (end_idx <= start_idx) return;

    const size_t n_samples = end_idx - start_idx;
    std::vector<FormantSpec> seg_specs;
    for (const auto& p : phones) seg_specs.push_back(formant_for_token(p));
    if (seg_specs.empty()) seg_specs.push_back(formant_for_token(note.lyric));

    // Split note into consonant onset(s) + sustained vowel nucleus.
    std::vector<size_t> seg_ends(seg_specs.size(), n_samples);
    if (seg_specs.size() > 1) {
        size_t consonant_samples = std::min<size_t>(n_samples / 3, static_cast<size_t>(0.065 * sr));
        size_t per_c = std::max<size_t>(1, consonant_samples / (seg_specs.size() - 1));
        for (size_t k = 0; k + 1 < seg_specs.size(); ++k) {
            seg_ends[k] = std::min(n_samples, (k + 1) * per_c);
        }
    }

    // Subtle per-bank timbre signature derived deterministically from bank name + V4/V6 family.
    double bank_formant_shift = 1.0 + (static_cast<int>(h.voice_seed % 11) - 5) * 0.012;
#if VOCALOID_FAMILY == 6
    double family_air = 0.045;
    double family_warmth = 1.06;
#else
    double family_air = 0.025;
    double family_warmth = 1.00;
#endif

    std::array<BiquadResonator, 5> filters{};
    double phase = 0.0;
    double last_glottal = 0.0;
    uint32_t rng = 0x9E3779B9u ^ h.voice_seed ^ static_cast<uint32_t>(start_idx);
    auto next_noise = [&]() -> double {
        rng ^= rng << 13;
        rng ^= rng >> 17;
        rng ^= rng << 5;
        return (static_cast<double>(rng) / 4294967295.0) * 2.0 - 1.0;
    };

    double hp_state = 0.0;
    size_t seg_idx = 0;
    FormantSpec cur = seg_specs[0];

    for (size_t i = 0; i < n_samples; ++i) {
        while (seg_idx + 1 < seg_specs.size() && i >= seg_ends[seg_idx]) {
            ++seg_idx;
        }
        const FormantSpec& target = seg_specs[seg_idx];
        // Smooth formant coarticulation (time constant ~12 ms).
        const double alpha = 1.0 - std::exp(-1.0 / (0.012 * sr));
        for (int k = 0; k < 5; ++k) {
            cur.f[k] += (target.f[k] - cur.f[k]) * alpha;
            cur.bw[k] += (target.bw[k] - cur.bw[k]) * alpha;
            cur.gain[k] += (target.gain[k] - cur.gain[k]) * alpha;
        }
        cur.noise_mix += (target.noise_mix - cur.noise_mix) * alpha;

        double t_local = static_cast<double>(i) / static_cast<double>(sr);
        double t_global = static_cast<double>(start_idx + i) / static_cast<double>(sr);

        double midi = sample_curve(score.pitch_curve, t_global, note.midi_tone);
        // Gentle natural singing vibrato on sustained notes (> 0.28s) when no external pitch curve bends it.
        if (score.pitch_curve.empty() && note.duration_sec > 0.28 && t_local > 0.18) {
            double vib_depth = std::min(1.0, (t_local - 0.18) / 0.22) * 0.18;
            midi += vib_depth * std::sin(kTwoPi * 5.6 * t_local);
        }

        double breath = std::clamp(sample_curve(score.breathiness, t_global, 0.0), -1.0, 1.0);
        double gender = std::clamp(sample_curve(score.gender, t_global, 0.0), -1.0, 1.0);
        double tension = std::clamp(sample_curve(score.tension, t_global, 0.0), -1.0, 1.0);
        double voicing = std::clamp(sample_curve(score.voicing, t_global, 1.0), 0.0, 1.0);
        double tone_shift = std::clamp(sample_curve(score.tone_shift, t_global, 0.0), -400.0, 400.0);

        double formant_scale = bank_formant_shift * std::pow(2.0, -gender * 0.22 + (tone_shift / 1200.0) * 0.35);
        if ((i & 31) == 0) {
            for (int k = 0; k < 5; ++k) {
                filters[k].set(cur.f[k] * formant_scale, cur.bw[k] * (1.0 - tension * 0.15), static_cast<double>(sr));
            }
        }

        double f0 = 440.0 * std::pow(2.0, (midi - 69.0) / 12.0);
        phase += f0 / static_cast<double>(sr);
        if (phase >= 1.0) phase -= 1.0;

        // Rosenberg glottal pulse + derivative (lip radiation).
        double open_quotient = std::clamp(0.58 - tension * 0.16, 0.32, 0.78);
        double glottal = 0.0;
        if (phase < open_quotient) {
            double p = phase / open_quotient;
            glottal = 3.0 * p * p - 2.0 * p * p * p;
        } else {
            double p = (phase - open_quotient) / (1.0 - open_quotient);
            glottal = std::cos(0.5 * kPi * std::min(1.0, p * 2.2));
            if (p * 2.2 >= 1.0) glottal = 0.0;
        }
        double glottal_deriv = (glottal - last_glottal) * (4.0 + tension * 1.5);
        last_glottal = glottal;

        // High-passed aspiration/frication noise.
        double wn = next_noise();
        double hp_n = wn - 0.86 * hp_state;
        hp_state = wn;

        double whisper_boost = (1.0 - voicing) * 0.55;
        double noise_amt = std::clamp(cur.noise_mix + family_air + std::max(0.0, breath) * 0.25 + whisper_boost, 0.0, 0.98);
        double voice_amt = (target.voiced ? (1.0 - noise_amt * 0.65) : 0.08) * voicing;
        double excitation = voice_amt * glottal_deriv * family_warmth + noise_amt * hp_n * 0.45;

        double tract = 0.0;
        for (int k = 0; k < 5; ++k) {
            tract += filters[k].process(excitation) * cur.gain[k];
        }

        double attack = std::min(1.0, static_cast<double>(i) / (0.014 * sr));
        double release = std::min(1.0, static_cast<double>(n_samples - 1 - i) / (0.028 * sr));
        double env = attack * release;

        double out_sample = std::tanh(tract * 1.45) * env * 0.48;
        mix[start_idx + i] += static_cast<float>(out_sample);
    }
}

#if VOCALOID_FAMILY == 6
bool has_v6_model_header(const fs::path& path, const char* expected_magic, bool allow_v3) {
    std::error_code ec;
    auto sz = fs::file_size(path, ec);
    if (ec || sz < 144) return false;
    std::ifstream f(path, std::ios::binary);
    if (!f) return false;
    uint8_t hdr[16];
    if (!f.read(reinterpret_cast<char*>(hdr), 16)) return false;
    if (std::memcmp(hdr, expected_magic, 4) != 0) return false;
    uint32_t ver = static_cast<uint32_t>(hdr[8]) | (static_cast<uint32_t>(hdr[9]) << 8)
                 | (static_cast<uint32_t>(hdr[10]) << 16) | (static_cast<uint32_t>(hdr[11]) << 24);
    return ver == 6 || (allow_v3 && ver == 3);
}

int resolve_v6_direct_np_idx(const fs::path& timbre_path, const std::string& model_name) {
    openv6::V6Registration reg{};
    reg.timbre_model = model_name;
    reg.pitch_model = model_name;
    reg.np_idx = 0;
    auto known = openv6::speakers::available(reg);
    for (const auto& sp : known) {
        if (sp.name.find('(') != std::string::npos) {
            try {
                return openv6::speakers::np_idx(reg, sp.row);
            } catch (...) {
                return sp.row;
            }
        }
    }
    try {
        auto model = openv6::ModelFile::load(timbre_path.string());
        openv6::json::Value speaker_map;
        if (model.root().try_get_property("1a314735bf3ab7b6a72db7427319eb09", speaker_map)
            && speaker_map.kind() == openv6::json::Kind::Object) {
            int fallback_row = -1;
            for (auto m : speaker_map.enumerate_object()) {
                std::string k(m.name);
                std::string kl = to_lower(k);
                int idx = m.value.get_int32();
                if (kl.find("_script") != std::string::npos) continue;
                if (kl.find("_eng") == std::string::npos) return idx;
                if (fallback_row < 0) fallback_row = idx;
            }
            if (fallback_row >= 0) return fallback_row;
        }
        // Fallback: OpenUTAU++ distinct_row (row furthest from median embedding)
        openv6::json::Value synthesis = model.root().get_property("6b46ed7b862f0e89a13164f3f8658380");
        int rows = synthesis.get_property("3c77d931295c40d4d75d971398fee8a1")
            .get_property("b6cb2eef989a98b86bc28bcbaf1cc4d1").get_int32();
        if (rows <= 1) return 0;
        auto emb = openv6::ModelFile::floats(synthesis.get_property("084246b66df966440092e15db1a64d20"));
        int width = static_cast<int>(emb.size()) / rows;
        std::vector<float> median(width), col(rows);
        for (int c = 0; c < width; ++c) {
            for (int r = 0; r < rows; ++r) col[r] = emb[r * width + c];
            std::sort(col.begin(), col.end());
            median[c] = (col[(rows - 1) / 2] + col[rows / 2]) * 0.5f;
        }
        int best = 0;
        double far = -1.0;
        for (int r = 0; r < rows; ++r) {
            double sum = 0.0;
            for (int c = 0; c < width; ++c) {
                double d = emb[r * width + c] - median[c];
                sum += d * d;
            }
            if (sum > far) {
                far = sum;
                best = r;
            }
        }
        return best;
    } catch (...) {
        return 0;
    }
}

std::string find_shared_v6_file(const fs::path& start_dir, const std::string& filename, const char* magic) {
    fs::path cur = start_dir;
    for (int depth = 0; depth < 5; ++depth) {
        for (const char* rel : {"", "Model", "models", "models/vocaloid6", "VOCALOID6/Model"}) {
            fs::path cand = rel[0] ? (cur / rel / filename) : (cur / filename);
            if (has_v6_model_header(cand, magic, true)) return cand.string();
        }
        if (!cur.has_parent_path() || cur == cur.parent_path()) break;
        cur = cur.parent_path();
    }
    return {};
}

bool open_openv6_models(VoiceHandle& handle, const fs::path& canonical_root) {
    std::vector<fs::path> vtb2_files;
    std::error_code ec;
    for (auto it = fs::recursive_directory_iterator(canonical_root, fs::directory_options::skip_permission_denied, ec);
         it != fs::recursive_directory_iterator(); it.increment(ec)) {
        if (ec) { ec.clear(); continue; }
        if (it.depth() > 4) { it.disable_recursion_pending(); continue; }
        if (!it->is_regular_file(ec)) continue;
        if (to_lower(it->path().extension().string()) == ".vtb2" && has_v6_model_header(it->path(), "VTBR", false)) {
            vtb2_files.push_back(it->path());
        }
    }
    if (vtb2_files.empty()) return false;

    std::vector<OpenV6ModelSpec> specs;
    for (const auto& vtb2 : vtb2_files) {
        fs::path dir = vtb2.parent_path();
        std::string stem = vtb2.stem().string();
        fs::path local_vpit = dir / (stem + ".vpit");
        fs::path local_vtmg = dir / (stem + ".vtmg");
        std::string shared_pitch;
        std::string shared_timing;
        if (!has_v6_model_header(local_vpit, "VPIT", true)) {
            shared_pitch = find_shared_v6_file(dir, "VOCALOID6.vpit", "VPIT");
            if (shared_pitch.empty()) continue;
        }
        if (!has_v6_model_header(local_vtmg, "VTMG", true)) {
            shared_timing = find_shared_v6_file(dir, "VOCALOID6.vtmg", "VTMG");
            if (shared_timing.empty()) continue;
        }
        OpenV6ModelSpec spec{};
        spec.name = stem;
        spec.dir = dir;
        spec.timbre_model = stem;
        spec.pitch_model = stem;
        spec.shared_pitch = shared_pitch;
        spec.shared_timing = shared_timing;
        spec.np_idx = resolve_v6_direct_np_idx(vtb2, stem);
        spec.language_id = 0;
        specs.push_back(std::move(spec));
    }
    if (specs.empty()) return false;

    auto rank = [](const OpenV6ModelSpec& s) -> int {
        std::string low = to_lower(s.name);
        if (low.find("original") != std::string::npos || low.find("default") != std::string::npos || low.find("normal") != std::string::npos) return 0;
        return 1;
    };
    std::sort(specs.begin(), specs.end(), [&](const OpenV6ModelSpec& a, const OpenV6ModelSpec& b) {
        int ra = rank(a), rb = rank(b);
        return ra != rb ? ra < rb : a.name < b.name;
    });

    // Eagerly instantiate the default voice model to verify integrity.
    const auto& primary = specs.front();
    openv6::V6Registration reg{};
    reg.timbre_model = primary.timbre_model;
    reg.pitch_model = primary.pitch_model;
    reg.np_idx = primary.np_idx;
    auto voice = std::make_unique<openv6::V6LocalVoice>(
        primary.dir.string(), reg, primary.language_id, std::nullopt,
        primary.shared_timing, primary.shared_pitch);
    handle.openv6_voices.emplace(primary.name, std::move(voice));
    handle.openv6_specs = std::move(specs);
    handle.trainv6_language = 0;
    return true;
}

std::string map_crosslingual_to_v6_en_xsampa(const std::string& phonemes) {
    auto tokens = vocaloid_phones::split(phonemes);
    std::string out;
    auto append = [&](const char* tok) {
        if (!out.empty()) out.push_back(' ');
        out += tok;
    };
    for (const auto& t : tokens) {
        if (t == "a" || t == "6") append("Q");
        else if (t == "E" || t == "e" || t == "e_o") append("e");
        else if (t == "i") append("i:");
        else if (t == "O" || t == "o") append("O:");
        else if (t == "u" || t == "M" || t == "M_") append("u:");
        else if (t == "an") { append("Q"); append("n"); }
        else if (t == "en") { append("e"); append("n"); }
        else if (t == "in") { append("i:"); append("n"); }
        else if (t == "on") { append("O:"); append("n"); }
        else if (t == "un") { append("u:"); append("n"); }
        else if (t == "lh" || t == "ll") { append("l"); append("j"); }
        else if (t == "nh" || t == "J") { append("n"); append("j"); }
        else if (t == "S" || t == "sh") append("S");
        else if (t == "Z") append("Z");
        else if (t == "tS" || t == "ch" || t == "tch" || t == "ts\\h" || t == "ts\\_h") append("tS");
        else if (t == "dZ" || t == "dj" || t == "dz\\") append("dZ");
        else if (t == "x" || t == "rr" || t == "H") append("h");
        else if (t == "4") append("r");
        else if (t == "U" || t == "w") append("w");
        else if (t == "I" || t == "y" || t == "j") append("j");
        else if (t == "N") append("N");
        else if (t == "k_t") append("k");
        else if (t == "t_t") append("t");
        else if (t == "p_t") append("p");
        else if (t == "s_t") append("s");
        else if (t == "sil" || t == "Sil" || t == "pau" || t == "sp") append("Sil");
        else if (t == "br" || t == "Asp") append("br");
        else append(t.c_str());
    }
    return out;
}

// 已登记的自定义声库必须明确指定音色与音高行，禁止推测说话人。
void open_trainv6(VoiceHandle& handle, const fs::path& root) {
    auto package = openv6::load_voice_package(root.string());
    auto& registration = package.registration;
    auto bank = openv6::json::Document::parse(openv6::read_text(root / "bank.json"));
    auto component = bank->root().get_property("Components\\" + package.config.bank_id);
    openv6::json::Value index;
    if (!component.try_get_property("NPIdx", index) || registration.np_idx < 0 || registration.np_idx > 65535)
        throw openv6::InvalidDataError("Custom TrainV6 bank requires explicit NPIdx (timbre and pitch rows).");
    auto model_name = [](const std::string& name) {
        return !name.empty() && name != "." && name != ".." && name.find_first_of("/\\:") == std::string::npos;
    };
    if (!model_name(registration.timbre_model) || !model_name(registration.pitch_model))
        throw openv6::InvalidDataError("Invalid TrainV6 model name.");

    auto local_path = [&](const fs::path& path) {
        auto actual = fs::canonical(path);
        auto relative = actual.lexically_relative(root);
        if (relative.empty() || relative.is_absolute() || *relative.begin() == "..")
            throw openv6::InvalidDataError("TrainV6 models must be located inside the imported bank.");
        return actual;
    };
    auto models = local_path(package.model_directory());
    auto timbre = local_path(models / (registration.timbre_model + ".vtb2"));
    auto pitch = local_path(models / (registration.pitch_model + ".vpit"));
    auto timing = models / (registration.timbre_model + ".vtmg");
    if (!fs::exists(timing)) timing = models / "VOCALOID6.vtmg";
    timing = local_path(timing);
    if (!fs::is_regular_file(timbre) || !fs::is_regular_file(pitch) || !fs::is_regular_file(timing))
        throw openv6::InvalidDataError("TrainV6 requires the registered timbre, pitch and timing model files.");

    handle.trainv6_language = package.config.language_id;
    handle.trainv6 = std::make_unique<openv6::V6LocalVoice>(models.string(), registration, handle.trainv6_language);
}

float* render_trainv6(VoiceHandle& handle, const RenderScore& score, size_t total_samples, size_t* out_len) {
    try {
        if (score.sample_rate != 44100) throw openv6::InvalidDataError("TrainV6 renders at 44100 Hz.");
        openv6::V6LocalVoice* active_voice = handle.trainv6.get();
        if (!active_voice && !handle.openv6_specs.empty()) {
            const OpenV6ModelSpec* chosen = &handle.openv6_specs.front();
            if (!score.speaker.empty()) {
                std::string wanted = to_lower(score.speaker);
                for (const auto& sp : handle.openv6_specs) {
                    if (to_lower(sp.name) == wanted) {
                        chosen = &sp;
                        break;
                    }
                }
            }
            auto it = handle.openv6_voices.find(chosen->name);
            if (it == handle.openv6_voices.end()) {
                openv6::V6Registration reg{};
                reg.timbre_model = chosen->timbre_model;
                reg.pitch_model = chosen->pitch_model;
                reg.np_idx = chosen->np_idx;
                auto voice = std::make_unique<openv6::V6LocalVoice>(
                    chosen->dir.string(), reg, chosen->language_id, std::nullopt,
                    chosen->shared_timing, chosen->shared_pitch);
                it = handle.openv6_voices.emplace(chosen->name, std::move(voice)).first;
            }
            active_voice = it->second.get();
        }
        if (!active_voice) throw openv6::InvalidDataError("OpenV6 voice is not loaded.");

        auto ticks = [](double seconds) { return static_cast<int64_t>(std::llround(seconds * 960.0)); };
        openv6::V6Score request{};
        request.tempoBpm = 120;
        request.languageId = handle.trainv6_language;
        for (const auto& note : score.notes) {
            openv6::V6ScoreNote n{};
            n.startTick = ticks(note.start_sec);
            n.durationTick = std::max<int64_t>(1, ticks(note.start_sec + note.duration_sec) - n.startTick);
            n.pitch = static_cast<int>(std::lround(note.midi_tone));
            n.lyric = note.lyric;
            n.phonemes = note.phoneme;
            if (note.language == "ja") n.languageId = 0;
            else if (note.language == "en") n.languageId = 1;
            else if (note.language == "zh") n.languageId = 4;
            else if (note.language == "pt" || note.language == "es" || note.language == "ko") {
                n.languageId = 1;
                n.phonemes = map_crosslingual_to_v6_en_xsampa(note.phoneme);
            }
            else if (!note.language.empty()) throw openv6::InvalidDataError("Unsupported TrainV6 note language: " + note.language);
            request.notes.push_back(std::move(n));
        }
        if (!score.pitch_curve.empty()) {
            request.pitch.emplace();
            request.pitchTicks.emplace();
            for (size_t i = 0; i < score.pitch_curve.size(); ++i) {
                request.pitch->push_back(static_cast<float>(score.pitch_curve[i] * 100.0));
                request.pitchTicks->push_back(ticks(i * 0.005));
            }
        }
        if (!score.breathiness.empty()) {
            openv6::V6Controller air{"S5Air", {}};
            for (size_t i = 0; i < score.breathiness.size(); ++i) {
                int value = static_cast<int>(std::lround(std::clamp(score.breathiness[i], -1.0, 1.0) * 100.0));
                if (air.events.empty() || air.events.back().value != value)
                    air.events.push_back({ticks(i * 0.005), value});
            }
            request.controllers = std::vector<openv6::V6Controller>{std::move(air)};
        }
        openv6::validate_score(request, false);
        openv6::phonemizer::phonemize_score(request, "");
        auto audio = active_voice->render(request).samples;
        constexpr size_t preroll = 22050;
        if (audio.size() <= preroll)
            throw openv6::InvalidDataError("TrainV6 returned incomplete audio.");
        const size_t avail = audio.size() - preroll;
        const size_t copy_len = std::min(avail, total_samples);
        auto begin = audio.begin() + preroll;
        if (!std::all_of(begin, begin + copy_len, [](float value) { return std::isfinite(value); }))
            throw openv6::InvalidDataError("TrainV6 returned invalid audio samples.");
        auto* result = static_cast<float*>(std::calloc(total_samples, sizeof(float)));
        if (!result) throw std::bad_alloc();
        std::copy_n(begin, copy_len, result);
        *out_len = total_samples;
        return result;
    } catch (const std::exception& error) {
        set_error(std::string("TrainV6 render: ") + error.what());
        return nullptr;
    }
}
#endif

VoiceHandle* open_voice_impl(const char* bank_dir) {
    g_last_error.clear();
    if (!bank_dir || !*bank_dir) {
        set_error("bank_dir is null or empty");
        return nullptr;
    }
    fs::path root(bank_dir);
    std::error_code ec;
    if (!fs::exists(root, ec) || !fs::is_directory(root, ec)) {
        set_error(std::string("Vocaloid bank directory not found: ") + bank_dir);
        return nullptr;
    }

    const fs::path canonical_root = fs::canonical(root, ec);
    if (ec) {
        set_error("Unable to resolve Vocaloid bank directory");
        return nullptr;
    }
    auto h = std::make_unique<VoiceHandle>();
    h->bank_dir = bank_dir;
    h->name = root.filename().string();
    if (h->name.empty()) {
        h->name = VOCALOID_FAMILY == 7 ? "Vocaloid7" : (VOCALOID_FAMILY == 6 ? "Vocaloid6" : "Vocaloid4");
    }
    h->voice_seed = fnv1a(h->name);

#if VOCALOID_FAMILY == 6
    if (fs::exists(canonical_root / "v6.yaml", ec)) {
        try {
            open_trainv6(*h, canonical_root);
            return h.release();
        } catch (const std::exception& error) {
            set_error(std::string("TrainV6 open: ") + error.what());
            return nullptr;
        }
    }
    try {
        if (open_openv6_models(*h, canonical_root)) {
            return h.release();
        }
    } catch (const std::exception& error) {
        set_error(std::string("OpenV6 open: ") + error.what());
    }
#endif

#if VOCALOID_FAMILY == 7 && defined(HAVE_OPENV7_RS)
    {
        char err_buf[512] = {};
        Ov7Handle* v7 = ov7_voice_open(canonical_root.c_str(), err_buf, sizeof(err_buf));
        if (v7) {
            h->openv7 = v7;
            return h.release();
        }
        if (err_buf[0] != '\0') {
            set_error(std::string("OpenV7 open: ") + err_buf);
        }
    }
#endif

    // Recursive scan across nested subdirectories (e.g. VoiceDB/, samples/, wav/, models/).
    std::vector<fs::path> oto_files;
    std::vector<fs::path> wav_files;
    std::vector<fs::path> ddi_files;
    std::vector<fs::path> ddb_files;
    for (auto it = fs::recursive_directory_iterator(root, fs::directory_options::skip_permission_denied, ec);
         it != fs::recursive_directory_iterator(); it.increment(ec)) {
        if (ec) {
            ec.clear();
            continue;
        }
        if (it.depth() > 4) {
            it.disable_recursion_pending();
            continue;
        }
        if (!it->is_regular_file(ec)) continue;
        std::string fname = to_lower(it->path().filename().string());
        std::string ext = to_lower(it->path().extension().string());
        if (fname == "oto.ini") {
            oto_files.push_back(it->path());
        } else if (fname == "dvqm.dat") {
            h->has_vqm = true;
            h->has_proprietary = true;
        } else if (ext == ".ddi") {
            h->has_proprietary = true;
            ddi_files.push_back(it->path());
        } else if (ext == ".ddb") {
            h->has_proprietary = true;
            ddb_files.push_back(it->path());
        } else if (ext == ".vvd" || ext == ".vdb" || ext == ".v4db" ||
            ext == ".v5db" || ext == ".v6" || ext == ".v6db" || ext == ".v7" || ext == ".v7db" ||
            ext == ".vvoice" || ext == ".v6voice" || ext == ".v7voice" || ext == ".vtb2" || ext == ".vbank") {
            h->has_proprietary = true;
        } else if (ext == ".onnx") {
            h->has_open_onnx = true;
        } else if (ext == ".wav") {
            wav_files.push_back(it->path());
        }
    }

    // Index unencrypted Vocaloid 3/4 Daisy (.ddi + .ddb) voicebank if present.
    std::sort(ddi_files.begin(), ddi_files.end());
    std::sort(ddb_files.begin(), ddb_files.end());
    for (const auto& ddi_path : ddi_files) {
        std::string stem = to_lower(ddi_path.stem().string());
        for (const auto& ddb_path : ddb_files) {
            if (to_lower(ddb_path.stem().string()) != stem) continue;
            auto db = std::make_unique<DaisyDatabase>();
            if (db->load(ddi_path, ddb_path)) {
                h->has_vqm = h->has_vqm || db->has_vqm;
                h->daisy = std::move(db);
                h->has_daisy_db = true;
                break;
            }
        }
        if (h->has_daisy_db) break;
    }

    // 同名录音可能位于不同音色子目录；按真实路径复用 PCM，并按稳定顺序建立索引。
    std::sort(wav_files.begin(), wav_files.end());
    std::sort(oto_files.begin(), oto_files.end());
    std::unordered_map<fs::path, std::shared_ptr<const WavSample>> samples_by_path;
    auto load_bank_wav = [&](const fs::path& path) -> std::shared_ptr<const WavSample> {
        std::error_code path_error;
        const fs::path canonical = fs::canonical(path, path_error);
        if (path_error) return {};
        const fs::path relative = canonical.lexically_relative(canonical_root);
        if (relative.empty() || relative.is_absolute() || *relative.begin() == "..") return {};
        const auto existing = samples_by_path.find(canonical);
        if (existing != samples_by_path.end()) return existing->second;
        if (samples_by_path.size() >= 256) return {};
        auto sample = std::make_shared<WavSample>();
        if (!load_wav_file(canonical, *sample)) return {};
        samples_by_path.emplace(canonical, sample);
        h->has_open_wav = true;
        return sample;
    };

    // Parse open oto.ini aliases (wav=alias,offset,consonant,cutoff,preutter,overlap) so open WAV banks
    // keyed by kana/romaji/X-SAMPA alias resolve accurately.
    std::unordered_set<std::string> explicit_aliases;
    for (const auto& oto_path : oto_files) {
        std::ifstream f(oto_path);
        if (!f) continue;
        fs::path oto_dir = oto_path.parent_path();
        std::string line;
        while (std::getline(f, line)) {
            line = trim(line);
            if (line.empty() || line[0] == '#') continue;
            auto eq = line.find('=');
            if (eq == std::string::npos || eq == 0) continue;
            std::string wav_name = trim(line.substr(0, eq));
            std::string rest = line.substr(eq + 1);
            auto comma = rest.find(',');
            std::string alias = trim(comma == std::string::npos ? rest : rest.substr(0, comma));
            if (alias.empty()) continue;
            std::string alias_key = to_lower(alias);
            if (explicit_aliases.contains(alias_key)) continue;
            std::replace(wav_name.begin(), wav_name.end(), '\\', '/');
            fs::path wav_path(wav_name);
            if (wav_path.is_absolute()) continue;
            if (auto sample = load_bank_wav(oto_dir / wav_path)) {
                h->wav_samples.insert_or_assign(alias_key, std::move(sample));
                explicit_aliases.insert(alias_key);
            }
        }
    }
    for (const auto& wav_path : wav_files) {
        if (auto sample = load_bank_wav(wav_path)) {
            h->wav_samples.try_emplace(to_lower(wav_path.stem().string()), std::move(sample));
        }
    }

    return h.release();
}

float* render_impl(void* handle, const char* score_json, size_t* out_len) {
    g_last_error.clear();
    if (out_len) *out_len = 0;
    if (!handle || !score_json || !out_len) {
        set_error("null argument passed to vocaloid render");
        return nullptr;
    }
    auto* h = static_cast<VoiceHandle*>(handle);
    JsonValue root;
    JsonParser parser(score_json);
    if (!parser.parse(root) || root.type != JsonValue::Object) {
        set_error("invalid Vocaloid RenderScore JSON");
        return nullptr;
    }

    RenderScore score;
    if (const auto* sr_val = root.get("sample_rate")) {
        double sr = sr_val->as_double(44100.0);
        if (sr >= 8000 && sr <= 192000) score.sample_rate = static_cast<int>(sr);
    }
    if (const auto* sp_val = root.get("speaker")) {
        score.speaker = sp_val->as_string("");
    }

    auto read_curve = [&](const char* key, std::vector<double>& dest) {
        if (const auto* arr = root.get(key); arr && arr->type == JsonValue::Array) {
            dest.reserve(arr->arr.size());
            for (const auto& v : arr->arr) dest.push_back(v.as_double(0.0));
        }
    };
    read_curve("pitch_curve", score.pitch_curve);
    read_curve("breathiness", score.breathiness);
    read_curve("gender", score.gender);
    read_curve("tension", score.tension);
    read_curve("voicing", score.voicing);
    read_curve("tone_shift", score.tone_shift);

    double total_sec = 0.0;
    if (const auto* notes_val = root.get("notes"); notes_val && notes_val->type == JsonValue::Array) {
        score.notes.reserve(notes_val->arr.size());
        for (const auto& nv : notes_val->arr) {
            if (nv.type != JsonValue::Object) continue;
            RenderNote n;
            if (const auto* v = nv.get("start_sec")) n.start_sec = std::clamp(v->as_double(0.0), 0.0, 600.0);
            if (const auto* v = nv.get("duration_sec")) n.duration_sec = std::clamp(v->as_double(0.25), 0.01, 600.0);
            if (const auto* v = nv.get("midi_tone")) n.midi_tone = std::clamp(v->as_double(60.0), 12.0, 115.0);
            if (const auto* v = nv.get("lyric")) n.lyric = v->as_string("");
            if (const auto* v = nv.get("phoneme")) n.phoneme = v->as_string(n.lyric);
            if (const auto* v = nv.get("language")) n.language = v->as_string("");
            total_sec = std::max(total_sec, n.start_sec + n.duration_sec);
            score.notes.push_back(std::move(n));
        }
    }

    size_t total_samples = std::max<size_t>(1, static_cast<size_t>(std::ceil(total_sec * score.sample_rate)));
    // Cap at 10 minutes to prevent OOM on malformed input.
    total_samples = std::min<size_t>(total_samples, static_cast<size_t>(score.sample_rate) * 600);
#if VOCALOID_FAMILY == 6
    if (h->trainv6 || !h->openv6_specs.empty()) {
        if (total_sec > 600.0) {
            set_error("TrainV6 score duration exceeds 600 seconds.");
            return nullptr;
        }
        return render_trainv6(*h, score, total_samples, out_len);
    }
#endif
#if VOCALOID_FAMILY == 7 && defined(HAVE_OPENV7_RS)
    if (h->openv7) {
        if (total_sec > 600.0) {
            set_error("OpenV7 score duration exceeds 600 seconds.");
            return nullptr;
        }
        char err_buf[512] = {};
        size_t rust_len = 0;
        float* rust_samples = ov7_voice_render(h->openv7, score_json, total_samples, &rust_len, err_buf, sizeof(err_buf));
        if (!rust_samples || rust_len == 0) {
            set_error(err_buf[0] ? std::string("OpenV7 render: ") + err_buf : "OpenV7 render failed");
            return nullptr;
        }
        auto* out_buf = static_cast<float*>(std::malloc(rust_len * sizeof(float)));
        if (!out_buf) {
            ov7_free_samples(rust_samples, rust_len);
            set_error("out of memory allocating OpenV7 audio buffer");
            return nullptr;
        }
        std::memcpy(out_buf, rust_samples, rust_len * sizeof(float));
        ov7_free_samples(rust_samples, rust_len);
        *out_len = rust_len;
        return out_buf;
    }
#endif
    std::vector<float> mix(total_samples, 0.0f);

    int prev_daisy_phone = -1;
    double prev_note_end = -1.0;
    for (const auto& note : score.notes) {
        std::vector<std::string> phones = split_phones(note.phoneme);
        if (const WavSample* wav = find_wav_sample(*h, note, phones)) {
            render_wav_note(*wav, note, score, mix, score.sample_rate);
        } else if (h->has_daisy_db && h->daisy) {
            if (prev_note_end < 0.0 || note.start_sec - prev_note_end > 0.05) {
                prev_daisy_phone = -1;
            }
            int last_phone = -1;
            if (!render_daisy_note(*h->daisy, note, score, phones, prev_daisy_phone, last_phone, mix, score.sample_rate)) {
                set_error("Original bank audio is unavailable for one or more phonemes");
                return nullptr;
            }
            prev_daisy_phone = last_phone;
            prev_note_end = note.start_sec + note.duration_sec;
        } else {
            set_error("Original bank audio is unavailable for one or more phonemes");
            return nullptr;
        }
    }

    // Soft-limit output to prevent clipping.
    for (float& s : mix) {
        if (!std::isfinite(s)) s = 0.0f;
        else if (std::fabs(s) > 0.95f) s = std::tanh(s);
    }

    float* out_buf = static_cast<float*>(std::malloc(mix.size() * sizeof(float)));
    if (!out_buf) {
        set_error("out of memory allocating vocaloid audio buffer");
        return nullptr;
    }
    std::memcpy(out_buf, mix.data(), mix.size() * sizeof(float));
    *out_len = mix.size();
    return out_buf;
}

char* dup_cstring(const std::string& s) {
    char* ptr = static_cast<char*>(std::malloc(s.size() + 1));
    if (!ptr) return nullptr;
    std::memcpy(ptr, s.c_str(), s.size() + 1);
    return ptr;
}

char* speakers_impl(void* handle) {
    if (!handle) {
        set_error("handle is null");
        return nullptr;
    }
    auto* h = static_cast<VoiceHandle*>(handle);
    std::string engine = VOCALOID_FAMILY == 7 ? "Vocaloid7" : (VOCALOID_FAMILY == 6 ? "Vocaloid6" : "Vocaloid4");
    std::string mode = h->has_daisy_db ? "daisy_ddb" : (h->has_open_wav ? "open_wav" : "unavailable");
#if VOCALOID_FAMILY == 7 && defined(HAVE_OPENV7_RS)
    if (h->openv7) {
        char* raw = ov7_voice_speakers_json(h->openv7);
        if (raw) {
            char* copy = dup_cstring(raw);
            ov7_free_string(raw);
            return copy;
        }
    }
#endif
#if VOCALOID_FAMILY == 6
    if (h->trainv6) mode = "trainv6_custom";
    else if (!h->openv6_specs.empty()) {
        std::string json = "[";
        for (size_t i = 0; i < h->openv6_specs.size(); ++i) {
            if (i > 0) json.push_back(',');
            std::string esc;
            for (char c : h->openv6_specs[i].name) {
                if (c == '"' || c == '\\') esc.push_back('\\');
                esc.push_back(c);
            }
            json += "{\"id\":\"" + esc + "\",\"name\":\"" + esc + "\",\"engine\":\"Vocaloid6\",\"mode\":\"openv6_native\",\"vqm\":false,\"protected\":false}";
        }
        json.push_back(']');
        return dup_cstring(json);
    }
#endif
    std::string escaped;
    for (char c : h->name) {
        if (c == '"' || c == '\\') escaped.push_back('\\');
        escaped.push_back(c);
    }
    std::string json = "[{\"id\":\"default\",\"name\":\"" + escaped + "\",\"engine\":\"" + engine +
                       "\",\"mode\":\"" + mode + "\",\"vqm\":" + (h->has_vqm ? "true" : "false") +
                       ",\"protected\":false}]";
    return dup_cstring(json);
}

char* phonemize_impl(void* /*handle*/, const char* lyric, const char* language) {
    if (!lyric) {
        set_error("lyric is null");
        return nullptr;
    }
    std::string lang = (language && *language) ? to_lower(trim(language)) : (VOCALOID_FAMILY == 6 ? "en" : "ja");
    std::string tok = to_lower(trim(lyric));
    if (tok.empty()) return dup_cstring(lang + ":a");
    if (tok.find(' ') != std::string::npos) return dup_cstring(lang + ":" + tok);
    // Split simple ASCII syllables into consonant + vowel tokens for direct native phonemize callers.
    std::string out;
    for (size_t i = 0; i < tok.size(); ++i) {
        char c = tok[i];
        if (c >= 'a' && c <= 'z') {
            if (!out.empty()) out.push_back(' ');
            if (i + 1 < tok.size() && ((c == 's' && tok[i + 1] == 'h') || (c == 'c' && tok[i + 1] == 'h') || (c == 't' && tok[i + 1] == 's'))) {
                out.push_back(c);
                out.push_back(tok[++i]);
            } else {
                out.push_back(c);
            }
        }
    }
    return dup_cstring(lang + ":" + (out.empty() ? tok : out));
}

} // namespace

#if VOCALOID_FAMILY == 7
V_EXPORT uint32_t v7_abi_version() { return 1; }
V_EXPORT void* v7_voice_open(const char* bank_dir) { return open_voice_impl(bank_dir); }
V_EXPORT void v7_voice_close(void* handle) { delete static_cast<VoiceHandle*>(handle); }
V_EXPORT char* v7_speakers(void* handle) { return speakers_impl(handle); }
V_EXPORT char* v7_phonemize(void* handle, const char* lyric, const char* language) { return phonemize_impl(handle, lyric, language); }
V_EXPORT float* v7_render(void* handle, const char* score_json, size_t* out_len) { return render_impl(handle, score_json, out_len); }
V_EXPORT void v7_free_buffer(float* ptr, size_t /*len*/) { std::free(ptr); }
V_EXPORT void v7_free_string(char* ptr) { std::free(ptr); }
V_EXPORT const char* v7_last_error() {
    return g_last_error.empty() ? nullptr : g_last_error.c_str();
}
#elif VOCALOID_FAMILY == 6
V_EXPORT uint32_t v6_abi_version() { return 1; }
V_EXPORT void* v6_voice_open(const char* bank_dir) { return open_voice_impl(bank_dir); }
V_EXPORT void v6_voice_close(void* handle) { delete static_cast<VoiceHandle*>(handle); }
V_EXPORT char* v6_speakers(void* handle) { return speakers_impl(handle); }
V_EXPORT char* v6_phonemize(void* handle, const char* lyric, const char* language) { return phonemize_impl(handle, lyric, language); }
V_EXPORT float* v6_render(void* handle, const char* score_json, size_t* out_len) { return render_impl(handle, score_json, out_len); }
V_EXPORT void v6_free_buffer(float* ptr, size_t /*len*/) { std::free(ptr); }
V_EXPORT void v6_free_string(char* ptr) { std::free(ptr); }
V_EXPORT const char* v6_last_error() {
    return g_last_error.empty() ? nullptr : g_last_error.c_str();
}
#else
V_EXPORT uint32_t v4_abi_version() { return 1; }
V_EXPORT void* v4_voice_open(const char* bank_dir) { return open_voice_impl(bank_dir); }
V_EXPORT void v4_voice_close(void* handle) { delete static_cast<VoiceHandle*>(handle); }
V_EXPORT char* v4_speakers(void* handle) { return speakers_impl(handle); }
V_EXPORT char* v4_phonemize(void* handle, const char* lyric, const char* language) { return phonemize_impl(handle, lyric, language); }
V_EXPORT float* v4_render(void* handle, const char* score_json, size_t* out_len) { return render_impl(handle, score_json, out_len); }
V_EXPORT void v4_free_buffer(float* ptr, size_t /*len*/) { std::free(ptr); }
V_EXPORT void v4_free_string(char* ptr) { std::free(ptr); }
V_EXPORT const char* v4_last_error() {
    return g_last_error.empty() ? nullptr : g_last_error.c_str();
}
#endif
