#pragma once

#include <cstddef>
#include <cstdint>
#include <vector>

namespace redtide {

struct RelocResult {
    std::vector<uint32_t> words;
    bool ok = false;
};

int64_t sign_extend(uint64_t val, unsigned bits);
void emit_abs_jump(std::vector<uint32_t>& out, uint64_t target, bool use_x17);
RelocResult relocate_arm64_prologue(const uint32_t* insns, size_t count, uint64_t orig_pc);

}
