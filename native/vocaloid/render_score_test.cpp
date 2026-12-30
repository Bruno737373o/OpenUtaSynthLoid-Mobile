#include <cmath>
#include <cstddef>
#include <cstdint>
#include <iostream>
#include <string>
#include "phoneme_tokens.h"

#if VOCALOID_FAMILY == 7
#define VOCALOID_ENTRY(name) v7_##name
#elif VOCALOID_FAMILY == 6
#define VOCALOID_ENTRY(name) v6_##name
#else
#define VOCALOID_ENTRY(name) v4_##name
#endif

extern "C" {
uint32_t VOCALOID_ENTRY(abi_version)();
void* VOCALOID_ENTRY(voice_open)(const char* path);
void VOCALOID_ENTRY(voice_close)(void* handle);
float* VOCALOID_ENTRY(render)(void* handle, const char* score, size_t* length);
void VOCALOID_ENTRY(free_buffer)(float* buffer, size_t length);
const char* VOCALOID_ENTRY(last_error)();
}

int main(int argc, char** argv) {
    const std::vector<std::string> expected = {"sh", "i:", "p"};
    if (vocaloid_phones::split("en:sh i: p") != expected
        || vocaloid_phones::split("sh i: p") != expected
        || !vocaloid_phones::is_english_vowel("i:")
        || !vocaloid_phones::is_english_vowel("O:")
        || vocaloid_phones::is_english_vowel("p")) return 4;
    if (argc != 2 || VOCALOID_ENTRY(abi_version)() != 1) return 1;
    void* handle = VOCALOID_ENTRY(voice_open)(argv[1]);
    if (!handle) return 2;

    std::string score = R"({"sample_rate":44100,"notes":[{"start_sec":0,"duration_sec":0.4,"midi_tone":60,"lyric":"あ","phoneme":"a"},{"start_sec":0.4,"duration_sec":0.4,"midi_tone":64,"lyric":"い","phoneme":"i"}],"pitch_curve":[60)";
    for (int i = 0; i < 159; ++i) score += ",60";
    score += "]}";

    bool passed = true;
    for (int attempt = 0; attempt < 3; ++attempt) {
        size_t length = 0;
        float* samples = VOCALOID_ENTRY(render)(handle, score.c_str(), &length);
        if (samples || length != 0) {
            const char* error = VOCALOID_ENTRY(last_error)();
            std::cerr << "Render failed: " << (error ? error : "no error") << '\n';
            if (samples) VOCALOID_ENTRY(free_buffer)(samples, length);
            passed = false;
            break;
        }
        passed = passed && VOCALOID_ENTRY(last_error)() != nullptr;
    }

    size_t badLength = 123;
    float* invalid = VOCALOID_ENTRY(render)(handle, "{\"notes\":[", &badLength);
    if (invalid) VOCALOID_ENTRY(free_buffer)(invalid, badLength);
    passed = passed && !invalid && badLength == 0 && VOCALOID_ENTRY(last_error)() != nullptr;
    VOCALOID_ENTRY(voice_close)(handle);
    return passed ? 0 : 3;
}
