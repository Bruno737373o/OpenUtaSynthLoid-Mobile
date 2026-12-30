#pragma once

#include <algorithm>
#include <array>
#include <string>
#include <string_view>
#include <vector>

namespace vocaloid_phones {

// 只移除语言标签，保留英语长元音 i:、u:、O: 中的冒号。
inline std::string_view strip_language_prefix(std::string_view text) {
    constexpr std::array<std::string_view, 6> languages = {"ja", "en", "zh", "ko", "es", "pt"};
    size_t colon = text.find(':');
    if (colon != std::string_view::npos
        && std::find(languages.begin(), languages.end(), text.substr(0, colon)) != languages.end()) {
        return text.substr(colon + 1);
    }
    return text;
}

inline std::vector<std::string> split(std::string_view text) {
    text = strip_language_prefix(text);
    std::vector<std::string> phones;
    constexpr std::string_view whitespace = " \t\r\n";
    size_t start = text.find_first_not_of(whitespace);
    while (start != std::string_view::npos) {
        size_t end = text.find_first_of(whitespace, start);
        phones.emplace_back(text.substr(start, end == std::string_view::npos ? end : end - start));
        if (end == std::string_view::npos) break;
        start = text.find_first_not_of(whitespace, end);
    }
    return phones;
}

inline bool is_english_vowel(std::string_view phone) {
    constexpr std::array<std::string_view, 25> vowels = {
        "@", "V", "e", "I", "i:", "{", "O:", "Q", "U", "u:", "@r",
        "eI", "aI", "OI", "@U", "aU", "I@", "e@", "U@", "O@", "Q@", "@l",
        "i", "u", "O"
    };
    return std::find(vowels.begin(), vowels.end(), phone) != vowels.end();
}

}
