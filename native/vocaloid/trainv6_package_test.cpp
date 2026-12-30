#include <chrono>
#include <filesystem>
#include <fstream>
#include <iostream>
#include <string>

extern "C" {
void* v6_voice_open(const char* path);
void v6_voice_close(void* handle);
const char* v6_last_error();
}

namespace fs = std::filesystem;

int main(int argc, char** argv) {
    if (argc != 2) return 1;
    auto root = fs::path(argv[1]) / ("trainv6-fixtures-" + std::to_string(std::chrono::steady_clock::now().time_since_epoch().count()));
    fs::create_directories(root);
    auto rejects = [&](const char* name, const std::string& index, const std::string& model_dir, bool invalid_models,
                       const std::string& expected) {
        auto bank = root / name;
        auto models = bank / "models";
        fs::create_directories(models);
        std::ofstream(bank / "v6.yaml") << "format_version: 1\nbank_id: custom\nlanguage_id: 0\nmodel_directory: " << model_dir << '\n';
        std::ofstream(bank / "bank.json") << R"({"Components\\custom":{"TModelName":"voice","PModelName":"pitch")" << index << "}}";
        if (invalid_models) {
            for (const auto* filename : {"voice.vtb2", "pitch.vpit", "voice.vtmg"})
                std::ofstream(models / filename, std::ios::binary) << "bad";
        }
        auto* handle = v6_voice_open(bank.string().c_str());
        if (handle) {
            v6_voice_close(handle);
            std::cerr << name << ": accepted invalid package\n";
            return false;
        }
        const char* error = v6_last_error();
        bool valid = error && std::string(error).find(expected) != std::string::npos;
        if (!valid) std::cerr << name << ": " << (error ? error : "missing error") << '\n';
        return valid;
    };
    bool passed = true;
    passed &= rejects("missing-row", "", "models", false, "NPIdx");
    passed &= rejects("invalid-index", ",\"NPIdx\":65536", "models", false, "NPIdx");
    passed &= rejects("missing-models", ",\"NPIdx\":513", "models", false, "voice.vtb2");
    passed &= rejects("path-escape", ",\"NPIdx\":513", "..", false, "inside the imported bank");
    passed &= rejects("invalid-models", ",\"NPIdx\":513", "models", true, "header");
    fs::remove_all(root);
    return passed ? 0 : 2;
}
