#include "arm64_reloc.hpp"

namespace redtide {

int64_t sign_extend(uint64_t val, unsigned bits) {
    uint64_t mask = 1ULL << (bits - 1);
    return static_cast<int64_t>((val ^ mask) - mask);
}

static void emit_u64(std::vector<uint32_t>& out, uint64_t v) {
    out.push_back(static_cast<uint32_t>(v & 0xFFFFFFFFULL));
    out.push_back(static_cast<uint32_t>((v >> 32) & 0xFFFFFFFFULL));
}

void emit_abs_jump(std::vector<uint32_t>& out, uint64_t target, bool use_x17) {
    uint32_t reg = use_x17 ? 17U : 16U;
    out.push_back(0x58000040U | reg);
    out.push_back(0xD61F0000U | (reg << 5));
    emit_u64(out, target);
}

static void emit_abs_call(std::vector<uint32_t>& out, uint64_t target) {
    out.push_back(0x58000060U | 17U);
    out.push_back(0xD63F0000U | (17U << 5));
    out.push_back(0x14000003U);
    emit_u64(out, target);
}

static void emit_load_imm64(std::vector<uint32_t>& out, uint32_t rd, uint64_t value) {
    if (rd == 31U) {
        return;
    }
    out.push_back(0x58000040U | (rd & 31U));
    out.push_back(0x14000003U);
    emit_u64(out, value);
}

RelocResult relocate_arm64_prologue(const uint32_t* insns, size_t count, uint64_t orig_pc) {
    RelocResult res;
    res.words.reserve(count * 6 + 4);
    const auto branches_into_prologue = [orig_pc, count](uint64_t dst) {
        return dst >= orig_pc && dst - orig_pc < count * sizeof(uint32_t);
    };
    for (size_t i = 0; i < count; ++i) {
        uint32_t ins = insns[i];
        uint64_t pc = orig_pc + i * 4ULL;

        if ((ins & 0xFC000000U) == 0x14000000U) {
            int64_t off = sign_extend(ins & 0x03FFFFFFU, 26) * 4;
            const uint64_t dst = static_cast<uint64_t>(static_cast<int64_t>(pc) + off);
            if (branches_into_prologue(dst)) return res;
            emit_abs_jump(res.words, dst, true);
            continue;
        }
        if ((ins & 0xFC000000U) == 0x94000000U) {
            int64_t off = sign_extend(ins & 0x03FFFFFFU, 26) * 4;
            const uint64_t dst = static_cast<uint64_t>(static_cast<int64_t>(pc) + off);
            if (branches_into_prologue(dst)) return res;
            emit_abs_call(res.words, dst);
            continue;
        }
        if ((ins & 0xFF000010U) == 0x54000000U) {
            int64_t off = sign_extend((ins >> 5) & 0x7FFFFU, 19) * 4;
            uint64_t dst = static_cast<uint64_t>(static_cast<int64_t>(pc) + off);
            if (branches_into_prologue(dst)) return res;
            uint32_t inv_cond = (ins & 0xFU) ^ 1U;
            res.words.push_back(0x54000000U | (5U << 5) | inv_cond);
            emit_abs_jump(res.words, dst, true);
            continue;
        }
        if ((ins & 0x7E000000U) == 0x34000000U) {
            int64_t off = sign_extend((ins >> 5) & 0x7FFFFU, 19) * 4;
            uint64_t dst = static_cast<uint64_t>(static_cast<int64_t>(pc) + off);
            if (branches_into_prologue(dst)) return res;
            uint32_t flipped = (ins ^ 0x01000000U) & 0xFF00001FU;
            res.words.push_back(flipped | (5U << 5));
            emit_abs_jump(res.words, dst, true);
            continue;
        }
        if ((ins & 0x7E000000U) == 0x36000000U) {
            int64_t off = sign_extend((ins >> 5) & 0x3FFFU, 14) * 4;
            uint64_t dst = static_cast<uint64_t>(static_cast<int64_t>(pc) + off);
            if (branches_into_prologue(dst)) return res;
            uint32_t flipped = (ins ^ 0x01000000U) & 0xFFF8001FU;
            res.words.push_back(flipped | (5U << 5));
            emit_abs_jump(res.words, dst, true);
            continue;
        }
        if ((ins & 0x9F000000U) == 0x90000000U) {
            uint32_t rd = ins & 0x1FU;
            uint64_t immlo = (ins >> 29) & 3U;
            uint64_t immhi = (ins >> 5) & 0x7FFFFU;
            int64_t off = sign_extend((immhi << 2) | immlo, 21) * 4096;
            uint64_t page = (pc & ~0xFFFULL) + static_cast<uint64_t>(off);
            emit_load_imm64(res.words, rd, page);
            continue;
        }
        if ((ins & 0x9F000000U) == 0x10000000U) {
            uint32_t rd = ins & 0x1FU;
            uint64_t immlo = (ins >> 29) & 3U;
            uint64_t immhi = (ins >> 5) & 0x7FFFFU;
            int64_t off = sign_extend((immhi << 2) | immlo, 21);
            uint64_t val = static_cast<uint64_t>(static_cast<int64_t>(pc) + off);
            emit_load_imm64(res.words, rd, val);
            continue;
        }
        if ((ins & 0xBF000000U) == 0x18000000U) {
            uint32_t rt = ins & 0x1FU;
            bool is_64 = (ins & 0x40000000U) != 0;
            int64_t off = sign_extend((ins >> 5) & 0x7FFFFU, 19) * 4;
            uint64_t addr = static_cast<uint64_t>(static_cast<int64_t>(pc) + off);
            emit_load_imm64(res.words, rt, addr);
            if (rt != 31U) {
                uint32_t ldr = (is_64 ? 0xF9400000U : 0xB9400000U) | (rt << 5) | rt;
                res.words.push_back(ldr);
            }
            continue;
        }
        if ((ins & 0xFF000000U) == 0x98000000U || (ins & 0x3F000000U) == 0x1C000000U) {
            return res;
        }
        res.words.push_back(ins);
    }
    emit_abs_jump(res.words, orig_pc + count * 4ULL, false);
    res.ok = true;
    return res;
}

}
