#pragma once

#include <cstddef>
#include <cstdint>
#include <optional>

namespace redtide {

inline std::optional<size_t> find_anort_sleep(const uint32_t* code, size_t words) {
    if (!code || words < 18) return std::nullopt;
    std::optional<size_t> found;
    for (size_t i = 0; i + 17 < words; ++i) {
        if (code[i] != 0xa9bd7bfdU || code[i + 1] != 0xf9000bf5U ||
            code[i + 2] != 0xa9024ff4U || code[i + 3] != 0x910003fdU ||
            code[i + 11] != 0xf9402909U || code[i + 12] != 0x5280014aU ||
            code[i + 13] != 0x92400929U || code[i + 14] != 0x9baa2120U ||
            code[i + 17] != 0x52800ca0U) continue;
        if (found) return std::nullopt;
        found = i;
    }
    return found;
}

inline std::optional<size_t> find_anort_tree_lookup(const uint32_t* code, size_t words) {
    if (!code || words < 5) return std::nullopt;
    std::optional<size_t> found;
    for (size_t i = 0; i + 4 < words; ++i) {
        if (code[i] != 0xf9400808U || code[i + 1] != 0xb4000128U ||
            code[i + 2] != 0x52800209U || code[i + 3] != 0x5280010aU ||
            code[i + 4] != 0xb940190bU) continue;
        if (found) return std::nullopt;
        found = i;
    }
    return found;
}

inline bool is_f6_scheduler(const uint32_t* code, size_t words) {
    static constexpr uint32_t signature[] = {
        0xa9ba7bfdU, 0xa9016ffcU, 0xa90267faU, 0xa9035ff8U, 0xa90457f6U,
        0xa9054ff4U, 0x910003fdU, 0xd103c3ffU, 0x5297cfb9U, 0x5296cca2U
    };
    if (!code || words < 10) return false;
    for (size_t i = 0; i < 10; ++i) if (code[i] != signature[i]) return false;
    return true;
}

inline bool is_vm_entry(const uint32_t* code, size_t words) {
    return code && words >= 2 && code[0] == 0xd1002000U && code[1] == 0x2a1f03e1U;
}

}  // namespace redtide
