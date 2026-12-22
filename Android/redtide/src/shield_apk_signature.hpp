#pragma once

#include <cstddef>
#include <cstdint>
#include <optional>

namespace redtide {

inline std::optional<size_t> find_apk_signature_probe(const uint32_t* code, size_t words) {
    if (!code || words < 18) return std::nullopt;
    std::optional<size_t> match;
    for (size_t i = 2; i + 1 < words; ++i) {
        if (code[i - 2] != 0xa9007d1fU ||
            (code[i - 1] & 0xffe00fffU) != 0xf84003a0U ||
            (code[i] & 0xfc000000U) != 0x94000000U ||
            (code[i + 1] & 0xffe00fffU) != 0xf84003a8U ||
            (code[i - 1] ^ code[i + 1]) != 8U) continue;
        int stage = 0;
        for (size_t j = i + 2; j < words && j <= i + 24; ++j) {
            if (stage == 0 && code[j] == 0xf9400508U) stage = 1;
            else if (stage == 1 && code[j] == 0xf100051fU) stage = 2;
            else if (stage == 2 && code[j] == 0x7a400800U) {
                stage = 3;
                break;
            }
        }
        if (stage != 3) continue;
        if (match) return std::nullopt;
        match = i;
    }
    return match;
}

}  // namespace redtide
