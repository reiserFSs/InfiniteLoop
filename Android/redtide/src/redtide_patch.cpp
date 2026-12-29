#include "offline_patch.hpp"

#include <array>
#include <cstring>

namespace redtide::offline {

namespace {

constexpr size_t kXUrlHeaderSize = 0x110;
constexpr size_t kXUrlTotalOffset = 0x18;
constexpr size_t kXUrlDataOffsetPos = 0x20;
constexpr size_t kXUrlObjectSizeOffset = 0x84;
constexpr size_t kXUrlSignatureOffset = 0xFC;
constexpr uint64_t kExpectedXUrlDataOffset = 0xE0;
constexpr char kXUrlSignature[20] = {
    0x10, 0x00, 0x00, 0x00, 'X', 'U', 'r', 'l', 'P', 'e',
    'r',  'f',  'i',  'x',  'C', 'o', 'n', 'f', 'i', 'g',
};

constexpr size_t kDexHeaderSize = 112;
constexpr size_t kDexChecksumOffset = 8;
constexpr size_t kDexSignatureOffset = 12;
constexpr size_t kDexHashStartOffset = 32;

constexpr std::string_view kClsCpNetEnum = "Lcom/kr/libcommon/tools/CpNetEnum;";

struct SdkKeyRule {
    std::string_view key;
    std::string_view suffix;
};

constexpr SdkKeyRule kSdkKeyRules[] = {
    {"KR_HOST", ""},
    {"KR_HOST_STANDBY", ""},
    {"KR_DATA_HOST", ""},
    {"KR_TE_HOST", "/"},
    {"KR_PRIVACY_HOST", "/pro"},
    {"KR_PRIVACY_HOST_STANDBY", "/pro"},
};

enum class DexPatchKind : uint8_t {
    kReturnConst4,
    kReturnStaticEnumField,
};

struct DexPatchRule {
    std::string_view class_desc;
    std::string_view method_name;
    std::string_view shorty;
    std::string_view return_type;
    std::string_view label;
    DexPatchKind kind;
    DexPatchFlag flag;
    uint8_t const_value;
    std::string_view field_class;
    std::string_view field_type;
    std::string_view field_name;
};

constexpr DexPatchRule kDexPatchRules[] = {
    {
        "Lcom/kr/libcommon/tools/CommonUtils;",
        "isNetworkConnected",
        "ZL",
        "Z",
        "CommonUtils.isNetworkConnected",
        DexPatchKind::kReturnConst4,
        kCommonUtilsConnected,
        1,
        "",
        "",
        "",
    },
    {
        "Lcom/kr/libcommon/tools/CpNetUtil;",
        "getNetType",
        "L",
        kClsCpNetEnum,
        "CpNetUtil.getNetType",
        DexPatchKind::kReturnStaticEnumField,
        kCpNetUtilWifi,
        0,
        kClsCpNetEnum,
        kClsCpNetEnum,
        "TYPE_WIFI",
    },
    {
        "Lcom/unity3d/player/NetworkConnectivity;",
        "b",
        "I",
        "I",
        "NetworkConnectivity.b",
        DexPatchKind::kReturnConst4,
        kUnityNetworkConnectivity,
        2,
        "",
        "",
        "",
    },
    {
        "Lcom/unity3d/player/NetworkConnectivityNougat;",
        "b",
        "I",
        "I",
        "NetworkConnectivityNougat.b",
        DexPatchKind::kReturnConst4,
        kUnityNetworkConnectivityNougat,
        2,
        "",
        "",
        "",
    },
};

constexpr size_t kMaxXUrlStringLen = 2048U;

constexpr bool validate_dex_rules() {
    for (const auto& rule : kDexPatchRules) {
        if (rule.kind == DexPatchKind::kReturnConst4 && rule.const_value > 7U) {
            return false;
        }
    }
    return true;
}

static_assert(validate_dex_rules());

struct DexView {
    std::span<const uint8_t> data;
    uint32_t string_ids_cnt = 0;
    uint32_t string_ids_off = 0;
    uint32_t type_ids_cnt = 0;
    uint32_t type_ids_off = 0;
    uint32_t proto_ids_cnt = 0;
    uint32_t proto_ids_off = 0;
    uint32_t field_ids_cnt = 0;
    uint32_t field_ids_off = 0;
    uint32_t method_ids_cnt = 0;
    uint32_t method_ids_off = 0;
    uint32_t class_defs_cnt = 0;
    uint32_t class_defs_off = 0;
};

inline uint16_t read_le16(const uint8_t* p) {
    return static_cast<uint16_t>(p[0]) | (static_cast<uint16_t>(p[1]) << 8);
}

inline uint32_t read_le32(const uint8_t* p) {
    return static_cast<uint32_t>(p[0]) |
           (static_cast<uint32_t>(p[1]) << 8) |
           (static_cast<uint32_t>(p[2]) << 16) |
           (static_cast<uint32_t>(p[3]) << 24);
}

inline uint64_t read_be64(const uint8_t* p) {
    uint64_t v = 0;
    for (int i = 0; i < 8; ++i) {
        v = (v << 8) | p[i];
    }
    return v;
}

inline void write_le16(uint8_t* p, uint16_t v) {
    p[0] = static_cast<uint8_t>(v & 0xFFU);
    p[1] = static_cast<uint8_t>((v >> 8) & 0xFFU);
}

inline void write_le32(uint8_t* p, uint32_t v) {
    for (int i = 0; i < 4; ++i) {
        p[i] = static_cast<uint8_t>((v >> (i * 8)) & 0xFFU);
    }
}

inline void write_be64(uint8_t* p, uint64_t v) {
    for (int i = 7; i >= 0; --i) {
        p[i] = static_cast<uint8_t>(v & 0xFFU);
        v >>= 8;
    }
}

inline uint32_t rotl32(uint32_t x, unsigned n) {
    return (x << n) | (x >> (32U - n));
}

inline size_t align4(size_t n) {
    return (n + size_t{3}) & ~size_t{3};
}

inline bool table_entry_offset(size_t total_size, uint32_t base_off, uint32_t idx, size_t stride, size_t& out_off) {
    const size_t base = static_cast<size_t>(base_off);
    if (base > total_size || stride == 0U) {
        return false;
    }
    const size_t avail = total_size - base;
    if (static_cast<size_t>(idx) >= avail / stride) {
        return false;
    }
    out_off = base + static_cast<size_t>(idx) * stride;
    return true;
}

bool has_control_char(std::string_view value) {
    for (unsigned char ch : value) {
        if (ch < 0x20U || ch == 0x7FU) {
            return true;
        }
    }
    return false;
}

bool has_even_preceding_backslashes(std::string_view text, size_t pos) {
    size_t count = 0;
    while (pos > 0 && text[pos - 1U] == '\\') {
        ++count;
        --pos;
    }
    return (count % 2U) == 0U;
}

DexView parse_dex_view(std::span<const uint8_t> data) {
    DexView v;
    v.data = data;
    v.string_ids_cnt = read_le32(data.data() + 0x38U);
    v.string_ids_off = read_le32(data.data() + 0x3CU);
    v.type_ids_cnt = read_le32(data.data() + 0x40U);
    v.type_ids_off = read_le32(data.data() + 0x44U);
    v.proto_ids_cnt = read_le32(data.data() + 0x48U);
    v.proto_ids_off = read_le32(data.data() + 0x4CU);
    v.field_ids_cnt = read_le32(data.data() + 0x50U);
    v.field_ids_off = read_le32(data.data() + 0x54U);
    v.method_ids_cnt = read_le32(data.data() + 0x58U);
    v.method_ids_off = read_le32(data.data() + 0x5CU);
    v.class_defs_cnt = read_le32(data.data() + 0x60U);
    v.class_defs_off = read_le32(data.data() + 0x64U);
    return v;
}

std::string strip_trailing_slashes(std::string_view value) {
    while (!value.empty() && value.back() == '/') {
        value.remove_suffix(1);
    }
    return std::string(value);
}

bool read_uleb128(std::span<const uint8_t> data, size_t& pos, uint32_t& out) {
    uint32_t result = 0;
    uint32_t shift = 0;
    for (int i = 0; i < 5; ++i) {
        if (pos >= data.size()) {
            return false;
        }
        const uint8_t byte = data[pos++];
        if (i == 4 && (byte & 0xF0U) != 0) {
            return false;
        }
        result |= static_cast<uint32_t>(byte & 0x7FU) << shift;
        if ((byte & 0x80U) == 0) {
            out = result;
            return true;
        }
        shift += 7;
    }
    return false;
}

bool dex_read_string(const DexView& dex, uint32_t sid, std::string_view& out) {
    size_t entry_off = 0;
    if (sid >= dex.string_ids_cnt || !table_entry_offset(dex.data.size(), dex.string_ids_off, sid, 4U, entry_off)) {
        return false;
    }
    size_t pos = read_le32(dex.data.data() + entry_off);
    uint32_t utf16_len = 0;
    if (!read_uleb128(dex.data, pos, utf16_len)) {
        return false;
    }
    (void)utf16_len;
    const size_t start = pos;
    while (pos < dex.data.size() && dex.data[pos] != 0) {
        ++pos;
    }
    if (pos >= dex.data.size()) {
        return false;
    }
    out = std::string_view(reinterpret_cast<const char*>(dex.data.data() + start), pos - start);
    return true;
}

bool dex_read_type(const DexView& dex, uint32_t tid, std::string_view& out) {
    size_t entry_off = 0;
    if (tid >= dex.type_ids_cnt || !table_entry_offset(dex.data.size(), dex.type_ids_off, tid, 4U, entry_off)) {
        return false;
    }
    return dex_read_string(dex, read_le32(dex.data.data() + entry_off), out);
}

int32_t dex_find_field(const DexView& dex, std::string_view cls_desc,
                       std::string_view type_desc, std::string_view field_name) {
    for (uint32_t i = 0; i < dex.field_ids_cnt; ++i) {
        size_t off = 0;
        if (!table_entry_offset(dex.data.size(), dex.field_ids_off, i, 8U, off)) {
            return -1;
        }
        const uint16_t cidx = read_le16(dex.data.data() + off);
        const uint16_t tidx = read_le16(dex.data.data() + off + 2U);
        const uint32_t nidx = read_le32(dex.data.data() + off + 4U);
        std::string_view name;
        std::string_view cls;
        std::string_view type;
        if (!dex_read_string(dex, nidx, name) || name != field_name) {
            continue;
        }
        if (dex_read_type(dex, cidx, cls) && cls == cls_desc &&
            dex_read_type(dex, tidx, type) && type == type_desc) {
            return static_cast<int32_t>(i);
        }
    }
    return -1;
}

bool is_target_class(std::string_view cls_desc) {
    for (const auto& rule : kDexPatchRules) {
        if (rule.class_desc == cls_desc) {
            return true;
        }
    }
    return false;
}

const DexPatchRule* match_dex_rule(std::string_view cls_desc, std::string_view mname,
                                   std::string_view shorty, std::string_view ret_type) {
    for (const auto& rule : kDexPatchRules) {
        if (rule.class_desc == cls_desc && rule.method_name == mname &&
            rule.shorty == shorty && rule.return_type == ret_type) {
            return &rule;
        }
    }
    return nullptr;
}

bool replace_dex_method_body(std::vector<uint8_t>& buf, uint32_t code_off,
                             std::span<const uint8_t> insns, std::string& error) {
    const size_t base = static_cast<size_t>(code_off);
    if (base > buf.size() || buf.size() - base < 16U) {
        error = "DEX code_item out of bounds";
        return false;
    }
    const uint16_t regs = read_le16(buf.data() + base);
    const uint16_t tries_size = read_le16(buf.data() + base + 6U);
    const uint32_t insns_units = read_le32(buf.data() + base + 12U);
    const size_t insns_off = base + 16U;
    if (regs < 1U) {
        error = "DEX method has registers_size < 1";
        return false;
    }
    if (tries_size != 0U) {
        error = "DEX method has try/catch handlers";
        return false;
    }
    if ((insns.size() % 2U) != 0 || static_cast<size_t>(insns_units) > (buf.size() - insns_off) / 2U) {
        error = "DEX replacement bytecode does not fit in method body";
        return false;
    }
    const size_t total_bytes = static_cast<size_t>(insns_units) * 2U;
    if (insns.size() > total_bytes) {
        error = "DEX replacement bytecode does not fit in method body";
        return false;
    }
    write_le32(buf.data() + base + 8U, 0U);
    std::memset(buf.data() + insns_off, 0, total_bytes);
    std::memcpy(buf.data() + insns_off, insns.data(), insns.size());
    return true;
}

bool apply_dex_rule(std::vector<uint8_t>& dex_bytes, const DexView& dex, uint32_t code_off,
                    const DexPatchRule& rule, std::string& error) {
    if (rule.kind == DexPatchKind::kReturnConst4) {
        const std::array<uint8_t, 4> ins = {
            0x12,
            static_cast<uint8_t>((rule.const_value & 0x0FU) << 4U),
            0x0F,
            0x00,
        };
        return replace_dex_method_body(dex_bytes, code_off, ins, error);
    }
    const int32_t field_idx = dex_find_field(dex, rule.field_class, rule.field_type, rule.field_name);
    if (field_idx < 0) {
        error = "Required static enum field not found: " + std::string(rule.field_name);
        return false;
    }
    if (field_idx > 0xFFFF) {
        error = "Static enum field index exceeds 16-bit range: " + std::string(rule.field_name);
        return false;
    }
    std::array<uint8_t, 6> ins = {0x62, 0x00, 0x00, 0x00, 0x11, 0x00};
    write_le16(ins.data() + 2U, static_cast<uint16_t>(field_idx));
    return replace_dex_method_body(dex_bytes, code_off, ins, error);
}

std::string escape_json_string(std::string_view value) {
    std::string out;
    out.reserve(value.size());
    for (char ch : value) {
        if (ch == '"' || ch == '\\') {
            out.push_back('\\');
        }
        out.push_back(ch);
    }
    return out;
}

bool replace_json_string_field(std::string& json, std::string_view key, std::string_view new_value, bool& malformed) {
    malformed = false;
    std::string needle;
    needle.reserve(key.size() + 2U);
    needle.push_back('"');
    needle.append(key);
    needle.push_back('"');

    const std::string escaped = escape_json_string(new_value);
    bool replaced = false;
    size_t search_pos = 0;
    while (search_pos < json.size()) {
        const size_t key_pos = json.find(needle, search_pos);
        if (key_pos == std::string::npos) {
            break;
        }
        search_pos = key_pos + needle.size();
        if (!has_even_preceding_backslashes(json, key_pos)) {
            continue;
        }
        size_t pos = search_pos;
        while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t' || json[pos] == '\r' || json[pos] == '\n')) {
            ++pos;
        }
        if (pos >= json.size() || json[pos] != ':') {
            continue;
        }
        ++pos;
        while (pos < json.size() && (json[pos] == ' ' || json[pos] == '\t' || json[pos] == '\r' || json[pos] == '\n')) {
            ++pos;
        }
        if (pos >= json.size() || json[pos] != '"') {
            continue;
        }
        const size_t value_start = pos + 1U;
        size_t value_end = value_start;
        while (value_end < json.size()) {
            if (json[value_end] == '\\') {
                if (value_end + 1U >= json.size()) {
                    value_end = json.size();
                    break;
                }
                value_end += 2U;
                continue;
            }
            if (json[value_end] == '"') {
                break;
            }
            ++value_end;
        }
        if (value_end >= json.size()) {
            malformed = true;
            return false;
        }
        json.replace(value_start, value_end - value_start, escaped);
        search_pos = value_start + escaped.size() + 1U;
        replaced = true;
    }
    return replaced;
}

void sha1_process_block(const uint8_t block[64], uint32_t state[5]) {
    uint32_t w[80];
    for (int i = 0; i < 16; ++i) {
        w[i] = (static_cast<uint32_t>(block[i * 4]) << 24) |
               (static_cast<uint32_t>(block[i * 4 + 1]) << 16) |
               (static_cast<uint32_t>(block[i * 4 + 2]) << 8) |
               static_cast<uint32_t>(block[i * 4 + 3]);
    }
    for (int i = 16; i < 80; ++i) {
        w[i] = rotl32(w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16], 1U);
    }

    uint32_t a = state[0];
    uint32_t b = state[1];
    uint32_t c = state[2];
    uint32_t d = state[3];
    uint32_t e = state[4];

    for (int i = 0; i < 80; ++i) {
        uint32_t f = 0;
        uint32_t k = 0;
        if (i < 20) {
            f = (b & c) | ((~b) & d);
            k = 0x5A827999U;
        } else if (i < 40) {
            f = b ^ c ^ d;
            k = 0x6ED9EBA1U;
        } else if (i < 60) {
            f = (b & c) | (b & d) | (c & d);
            k = 0x8F1BBCDCU;
        } else {
            f = b ^ c ^ d;
            k = 0xCA62C1D6U;
        }
        const uint32_t temp = rotl32(a, 5U) + f + e + k + w[i];
        e = d;
        d = c;
        c = rotl32(b, 30U);
        b = a;
        a = temp;
    }

    state[0] += a;
    state[1] += b;
    state[2] += c;
    state[3] += d;
    state[4] += e;
}

}

uint32_t compute_adler32(std::span<const uint8_t> data) {
    constexpr uint32_t kMod = 65521U;
    uint32_t a = 1U;
    uint32_t b = 0U;
    for (uint8_t byte : data) {
        a += byte;
        if (a >= kMod) {
            a -= kMod;
        }
        b += a;
        if (b >= kMod) {
            b -= kMod;
        }
    }
    return (b << 16) | a;
}

void compute_sha1(std::span<const uint8_t> data, uint8_t out_digest[20]) {
    uint32_t state[5] = {
        0x67452301U, 0xEFCDAB89U, 0x98BADCFEU, 0x10325476U, 0xC3D2E1F0U,
    };

    size_t offset = 0;
    while (offset + 64U <= data.size()) {
        sha1_process_block(data.data() + offset, state);
        offset += 64U;
    }

    uint8_t tail[128] = {};
    const size_t rem = data.size() - offset;
    if (rem > 0) {
        std::memcpy(tail, data.data() + offset, rem);
    }
    tail[rem] = 0x80U;

    const size_t tail_len = (rem + 9U <= 64U) ? 64U : 128U;
    const uint64_t bit_len = static_cast<uint64_t>(data.size()) * 8ULL;
    write_be64(tail + tail_len - 8U, bit_len);

    sha1_process_block(tail, state);
    if (tail_len == 128U) {
        sha1_process_block(tail + 64U, state);
    }

    for (int i = 0; i < 5; ++i) {
        out_digest[i * 4] = static_cast<uint8_t>((state[i] >> 24) & 0xFFU);
        out_digest[i * 4 + 1] = static_cast<uint8_t>((state[i] >> 16) & 0xFFU);
        out_digest[i * 4 + 2] = static_cast<uint8_t>((state[i] >> 8) & 0xFFU);
        out_digest[i * 4 + 3] = static_cast<uint8_t>(state[i] & 0xFFU);
    }
}

XUrlPatchResult patch_xurl_config(std::span<const uint8_t> input, std::string_view server_origin) {
    XUrlPatchResult result;
    const std::string base = strip_trailing_slashes(server_origin);
    if (base.empty()) {
        result.error = "Server origin is empty";
        return result;
    }
    if (has_control_char(base)) {
        result.error = "Server origin contains control characters";
        return result;
    }
    if (input.size() < kXUrlHeaderSize) {
        result.error = "XUrlPerfixConfig is smaller than header size";
        return result;
    }
    if (read_be64(input.data() + kXUrlTotalOffset) != input.size()) {
        result.error = "XUrlPerfixConfig header total size mismatch";
        return result;
    }
    if (read_be64(input.data() + kXUrlDataOffsetPos) != kExpectedXUrlDataOffset) {
        result.error = "Unexpected XUrlPerfixConfig data offset";
        return result;
    }
    const uint64_t expected_obj_size = static_cast<uint64_t>(input.size()) - kExpectedXUrlDataOffset;
    if (expected_obj_size > UINT32_MAX ||
        static_cast<uint64_t>(read_le32(input.data() + kXUrlObjectSizeOffset)) != expected_obj_size) {
        result.error = "XUrlPerfixConfig object size mismatch";
        return result;
    }
    if (std::memcmp(input.data() + kXUrlSignatureOffset, kXUrlSignature, sizeof(kXUrlSignature)) != 0) {
        result.error = "Unexpected XUrlPerfixConfig signature";
        return result;
    }

    std::vector<uint32_t> group_counts;
    size_t pos = kXUrlHeaderSize;
    while (pos + 4U <= input.size()) {
        const uint32_t count = read_le32(input.data() + pos);
        pos += 4U;
        if (count == 0U || count > 64U) {
            result.error = "Malformed XUrlPerfixConfig entry";
            return result;
        }
        group_counts.push_back(count);
        for (uint32_t i = 0; i < count; ++i) {
            if (pos + 4U > input.size()) {
                result.error = "Malformed XUrlPerfixConfig entry";
                return result;
            }
            const uint32_t str_len = read_le32(input.data() + pos);
            pos += 4U;
            const size_t remaining = input.size() - pos;
            if (str_len > kMaxXUrlStringLen || str_len > remaining) {
                result.error = "Malformed XUrlPerfixConfig entry";
                return result;
            }
            const size_t padded = align4(static_cast<size_t>(str_len));
            if (padded > remaining) {
                result.error = "Malformed XUrlPerfixConfig entry";
                return result;
            }
            result.original_urls.emplace_back(reinterpret_cast<const char*>(input.data() + pos), str_len);
            pos += padded;
        }
    }
    if (pos != input.size() || result.original_urls.empty()) {
        result.error = "XUrlPerfixConfig trailing bytes or missing entries";
        return result;
    }

    result.target_url = base + "/prod";
    if (result.target_url.size() > kMaxXUrlStringLen) {
        result.error = "Target URL exceeds maximum XUrlPerfixConfig string length";
        return result;
    }
    const uint32_t target_len = static_cast<uint32_t>(result.target_url.size());
    const size_t target_padded = align4(static_cast<size_t>(target_len));

    std::vector<uint8_t> str_entry(4U + target_padded, 0);
    write_le32(str_entry.data(), target_len);
    std::memcpy(str_entry.data() + 4U, result.target_url.data(), target_len);

    const size_t total_out = kXUrlHeaderSize + group_counts.size() * 4U +
                             result.original_urls.size() * str_entry.size();
    result.bytes.reserve(total_out);
    result.bytes.insert(result.bytes.end(), input.begin(), input.begin() + static_cast<ptrdiff_t>(kXUrlHeaderSize));
    uint8_t count_buf[4];
    for (uint32_t count : group_counts) {
        write_le32(count_buf, count);
        result.bytes.insert(result.bytes.end(), count_buf, count_buf + 4U);
        for (uint32_t i = 0; i < count; ++i) {
            result.bytes.insert(result.bytes.end(), str_entry.begin(), str_entry.end());
        }
    }

    const uint64_t new_total = result.bytes.size();
    const uint64_t new_obj_size = new_total - kExpectedXUrlDataOffset;
    if (new_obj_size > UINT32_MAX) {
        result.error = "XUrlPerfixConfig output object size overflow";
        result.bytes.clear();
        return result;
    }
    write_be64(result.bytes.data() + kXUrlTotalOffset, new_total);
    write_le32(result.bytes.data() + kXUrlObjectSizeOffset, static_cast<uint32_t>(new_obj_size));
    result.ok = true;
    return result;
}

SdkConfigPatchResult patch_sdk_config(std::string_view input_json, std::string_view server_origin) {
    SdkConfigPatchResult result;
    const std::string base = strip_trailing_slashes(server_origin);
    if (base.empty()) {
        result.error = "Server origin is empty";
        return result;
    }
    if (has_control_char(base)) {
        result.error = "Server origin contains control characters";
        return result;
    }

    result.json.assign(input_json);
    for (const auto& rule : kSdkKeyRules) {
        const std::string value = base + std::string(rule.suffix);
        bool malformed = false;
        if (replace_json_string_field(result.json, rule.key, value, malformed)) {
            ++result.replaced_keys;
        } else if (malformed) {
            result.error = "Malformed JSON string value";
            result.json.clear();
            return result;
        }
    }
    if (result.replaced_keys == 0) {
        result.error = "No matching KR_* host keys found in SDK config";
        return result;
    }
    result.ok = true;
    return result;
}

DexPatchResult patch_dex_offline_checks(std::vector<uint8_t>& dex_bytes, std::string_view dex_name) {
    DexPatchResult result;
    if (dex_bytes.size() < kDexHeaderSize || std::memcmp(dex_bytes.data(), "dex\n", 4) != 0) {
        result.ok = true;
        return result;
    }

    const DexView dex = parse_dex_view(dex_bytes);
    std::vector<uint8_t> working;
    for (uint32_t i = 0; i < dex.class_defs_cnt; ++i) {
        size_t cd_off = 0;
        if (!table_entry_offset(dex.data.size(), dex.class_defs_off, i, 32U, cd_off)) {
            result.error = "DEX class_def out of bounds";
            return result;
        }
        const uint32_t cls_idx = read_le32(dex.data.data() + cd_off);
        const uint32_t cdata_off = read_le32(dex.data.data() + cd_off + 24U);
        if (cdata_off == 0) {
            continue;
        }
        std::string_view cls_desc;
        if (!dex_read_type(dex, cls_idx, cls_desc) || !is_target_class(cls_desc)) {
            continue;
        }

        size_t pos = cdata_off;
        uint32_t static_fields = 0;
        uint32_t instance_fields = 0;
        uint32_t direct_methods = 0;
        uint32_t virtual_methods = 0;
        if (!read_uleb128(dex.data, pos, static_fields) || !read_uleb128(dex.data, pos, instance_fields) ||
            !read_uleb128(dex.data, pos, direct_methods) || !read_uleb128(dex.data, pos, virtual_methods)) {
            result.error = "Truncated DEX class_data_item";
            return result;
        }
        const uint64_t total_fields = static_cast<uint64_t>(static_fields) + static_cast<uint64_t>(instance_fields);
        for (uint64_t f = 0; f < total_fields; ++f) {
            uint32_t dummy = 0;
            if (!read_uleb128(dex.data, pos, dummy) || !read_uleb128(dex.data, pos, dummy)) {
                result.error = "Truncated DEX field entry";
                return result;
            }
        }

        for (uint32_t method_count : {direct_methods, virtual_methods}) {
            uint32_t mid = 0;
            for (uint32_t m = 0; m < method_count; ++m) {
                uint32_t diff = 0;
                uint32_t access_flags = 0;
                uint32_t code_off = 0;
                if (!read_uleb128(dex.data, pos, diff) || !read_uleb128(dex.data, pos, access_flags) ||
                    !read_uleb128(dex.data, pos, code_off)) {
                    result.error = "Truncated DEX method entry";
                    return result;
                }
                (void)access_flags;
                if (mid >= dex.method_ids_cnt || diff >= dex.method_ids_cnt - mid) {
                    result.error = "DEX method index out of bounds";
                    return result;
                }
                mid += diff;
                if (code_off == 0) {
                    continue;
                }
                size_t mp = 0;
                if (!table_entry_offset(dex.data.size(), dex.method_ids_off, mid, 8U, mp)) {
                    continue;
                }
                const uint16_t pidx = read_le16(dex.data.data() + mp + 2U);
                const uint32_t nidx = read_le32(dex.data.data() + mp + 4U);
                size_t pp = 0;
                if (pidx >= dex.proto_ids_cnt || !table_entry_offset(dex.data.size(), dex.proto_ids_off, pidx, 12U, pp)) {
                    continue;
                }

                std::string_view mname;
                std::string_view shorty;
                std::string_view ret_type;
                if (!dex_read_string(dex, nidx, mname) ||
                    !dex_read_string(dex, read_le32(dex.data.data() + pp), shorty) ||
                    !dex_read_type(dex, read_le32(dex.data.data() + pp + 4U), ret_type)) {
                    continue;
                }

                const DexPatchRule* rule = match_dex_rule(cls_desc, mname, shorty, ret_type);
                if (!rule) {
                    continue;
                }
                if (working.empty()) {
                    working = dex_bytes;
                }
                if (!apply_dex_rule(working, dex, code_off, *rule, result.error)) {
                    result.patch_mask = kNone;
                    result.modified = false;
                    result.patched_methods.clear();
                    return result;
                }
                result.patch_mask |= rule->flag;
                result.modified = true;
                result.patched_methods.push_back(std::string(dex_name) + ":" + std::string(rule->label));
            }
        }
    }

    if (result.modified) {
        compute_sha1(std::span<const uint8_t>(working).subspan(kDexHashStartOffset),
                     working.data() + kDexSignatureOffset);
        const uint32_t adler = compute_adler32(std::span<const uint8_t>(working).subspan(kDexSignatureOffset));
        write_le32(working.data() + kDexChecksumOffset, adler);
        dex_bytes.swap(working);
    }
    result.ok = true;
    return result;
}

}
