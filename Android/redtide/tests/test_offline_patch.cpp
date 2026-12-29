#include "offline_patch.hpp"

#include <cassert>
#include <cstdint>
#include <cstring>
#include <iostream>
#include <string>
#include <vector>

namespace {

void write_le32(uint8_t* p, uint32_t v) {
    for (int i = 0; i < 4; ++i) p[i] = static_cast<uint8_t>((v >> (i * 8)) & 0xFFU);
}

void write_be64(uint8_t* p, uint64_t v) {
    for (int i = 7; i >= 0; --i) {
        p[i] = static_cast<uint8_t>(v & 0xFFU);
        v >>= 8;
    }
}

uint32_t read_le32(const uint8_t* p) {
    return static_cast<uint32_t>(p[0]) | (static_cast<uint32_t>(p[1]) << 8) |
           (static_cast<uint32_t>(p[2]) << 16) | (static_cast<uint32_t>(p[3]) << 24);
}

uint64_t read_be64(const uint8_t* p) {
    uint64_t v = 0;
    for (int i = 0; i < 8; ++i) v = (v << 8) | p[i];
    return v;
}

std::vector<uint8_t> make_xurl_fixture(const std::vector<std::vector<std::string>>& groups) {
    std::vector<uint8_t> buf(0x110, 0);
    write_be64(buf.data() + 0x20, 0xE0);
    static const char kSig[20] = {
        0x10, 0x00, 0x00, 0x00, 'X', 'U', 'r', 'l', 'P', 'e',
        'r',  'f',  'i',  'x',  'C', 'o', 'n', 'f', 'i', 'g',
    };
    std::memcpy(buf.data() + 0xFC, kSig, sizeof(kSig));
    for (const auto& group : groups) {
        uint8_t count_buf[4];
        write_le32(count_buf, static_cast<uint32_t>(group.size()));
        buf.insert(buf.end(), count_buf, count_buf + 4U);
        for (const auto& u : group) {
            const uint32_t len = static_cast<uint32_t>(u.size());
            const uint32_t padded = (len + 3U) & ~3U;
            std::vector<uint8_t> entry(4U + padded, 0);
            write_le32(entry.data(), len);
            std::memcpy(entry.data() + 4U, u.data(), len);
            buf.insert(buf.end(), entry.begin(), entry.end());
        }
    }
    write_be64(buf.data() + 0x18, buf.size());
    write_le32(buf.data() + 0x84, static_cast<uint32_t>(buf.size() - 0xE0));
    return buf;
}

}

int main() {
    const std::string abc = "abc";
    const std::span<const uint8_t> abc_span(reinterpret_cast<const uint8_t*>(abc.data()), abc.size());
    uint8_t digest[20] = {};
    redtide::offline::compute_sha1(abc_span, digest);
    static const uint8_t kExpectedSha1[20] = {
        0xa9, 0x99, 0x3e, 0x36, 0x47, 0x06, 0x81, 0x6a, 0xba, 0x3e,
        0x25, 0x71, 0x78, 0x50, 0xc2, 0x6c, 0x9c, 0xd0, 0xd8, 0x9d,
    };
    assert(std::memcmp(digest, kExpectedSha1, sizeof(kExpectedSha1)) == 0);
    assert(redtide::offline::compute_adler32(abc_span) == 0x024d0127U);

    const std::vector<std::vector<std::string>> orig_groups = {
        {"http://dev-jpcdn-ak.pgr-game.com/dev"},
        {"http://pre-jpcdn-ak.pgr-game.com/pre"},
        {"http://prod-jpcdn-ak.pgr-game.com/prod"},
        {"http://dev-jpcdn-aliyun.pgr-game.com/dev"},
        {"http://prod-jpcdn-aliyun.pgr-game.com/prod"},
        {"http://pre-jpcdn-aliyun.pgr-game.com/pre"},
    };
    const auto fixture = make_xurl_fixture(orig_groups);
    const auto xres = redtide::offline::patch_xurl_config(fixture, "http://127.0.0.1:8080/");
    assert(xres.ok);
    assert(xres.original_urls.size() == 6);
    assert(xres.target_url == "http://127.0.0.1:8080/prod");
    assert(read_be64(xres.bytes.data() + 0x18) == xres.bytes.size());
    assert(read_le32(xres.bytes.data() + 0x84) == static_cast<uint32_t>(xres.bytes.size() - 0xE0));

    const auto roundtrip = redtide::offline::patch_xurl_config(xres.bytes, "http://127.0.0.1:8080");
    assert(roundtrip.ok);
    for (const auto& u : roundtrip.original_urls) {
        assert(u == "http://127.0.0.1:8080/prod");
    }

    const std::vector<std::vector<std::string>> cn_groups = {
        {"http://dev-zspns-txcdn.kurogame.com/dev", "http://dev-zspns-volccdn.kurogame.com/dev"},
        {"https://prod-zspns-txcdn.kurogame.com/prod", "https://prod-zspns-volccdn.kurogame.com/prod",
         "https://prod-zspnsalicdn.kurogame.com/prod"},
    };
    const auto cn_fixture = make_xurl_fixture(cn_groups);
    const auto cn_res = redtide::offline::patch_xurl_config(cn_fixture, "http://127.0.0.1:8080");
    assert(cn_res.ok);
    assert(cn_res.original_urls.size() == 5);
    assert(read_be64(cn_res.bytes.data() + 0x18) == cn_res.bytes.size());
    assert(read_le32(cn_res.bytes.data() + 0x84) == static_cast<uint32_t>(cn_res.bytes.size() - 0xE0));
    const auto cn_roundtrip = redtide::offline::patch_xurl_config(cn_res.bytes, "http://127.0.0.1:8080");
    assert(cn_roundtrip.ok && cn_roundtrip.original_urls.size() == 5);
    for (const auto& u : cn_roundtrip.original_urls) {
        assert(u == "http://127.0.0.1:8080/prod");
    }

    auto bad_xurl = fixture;
    bad_xurl[0xFC] ^= 0xFFU;
    assert(!redtide::offline::patch_xurl_config(bad_xurl, "http://127.0.0.1:8080").ok);

    auto bad_obj_size = fixture;
    write_le32(bad_obj_size.data() + 0x84, read_le32(bad_obj_size.data() + 0x84) + 4U);
    assert(!redtide::offline::patch_xurl_config(bad_obj_size, "http://127.0.0.1:8080").ok);

    auto overflow_xurl = fixture;
    write_le32(overflow_xurl.data() + 0x114, 0xFFFFFFFDU);
    assert(!redtide::offline::patch_xurl_config(overflow_xurl, "http://127.0.0.1:8080").ok);

    const std::string sdk_dup_val =
        R"({"LABEL":"KR_HOST","KR_HOST":"https://a.example","NESTED":{"KR_HOST":"https://b.example"}})";
    const auto dup_res = redtide::offline::patch_sdk_config(sdk_dup_val, R"(http://127.0.0.1:8080)");
    assert(dup_res.ok && dup_res.replaced_keys == 1);
    assert(dup_res.json.find(R"("LABEL":"KR_HOST")") != std::string::npos);
    assert(dup_res.json.find(R"("KR_HOST":"http://127.0.0.1:8080")") != std::string::npos);
    assert(dup_res.json.find(R"("NESTED":{"KR_HOST":"http://127.0.0.1:8080"})") != std::string::npos);

    const auto esc_res = redtide::offline::patch_sdk_config(
        R"({"KR_HOST":"https://a.example"})", R"(http://127.0.0.1:8080/a"b\c)");
    assert(esc_res.ok);
    assert(esc_res.json == R"({"KR_HOST":"http://127.0.0.1:8080/a\"b\\c"})");

    assert(!redtide::offline::patch_sdk_config(R"({"KR_HOST":"https://a.example"})", "http://127.0.0.1:8080\n").ok);
    assert(!redtide::offline::patch_xurl_config(fixture, "http://127.0.0.1:8080\t").ok);
    assert(!redtide::offline::patch_xurl_config(fixture, "http://example.com/" + std::string(2050, 'a')).ok);
    assert(!redtide::offline::patch_sdk_config(
                R"({"KR_HOST":"https://a.example","KR_HOST":"unterminated)", "http://127.0.0.1:8080")
                .ok);
    const auto escaped_key_res = redtide::offline::patch_sdk_config(
        R"({"NOTE":"\"KR_HOST\":\"keep\"","KR_HOST":"https://a.example"})", "http://127.0.0.1:8080");
    assert(escaped_key_res.ok && escaped_key_res.replaced_keys == 1);
    assert(escaped_key_res.json.find(R"("KR_HOST":"http://127.0.0.1:8080")") != std::string::npos);
    assert(escaped_key_res.json.find(R"(\"KR_HOST\":\"keep\")") != std::string::npos);

    const std::string sdk_in =
        R"({"KR_HOST":"https:\/\/sdkapi.kurogame.com","KR_HOST_STANDBY":"https:\/\/sdkapi.kurogame.xyz",)"
        R"("KR_DATA_HOST":"https:\/\/mp-cn-sdklog.kurogames.com","KR_TE_HOST":"https:\/\/te.kurogame.xyz\/",)"
        R"("KR_PRIVACY_HOST":"https:\/\/pro.kurogame.com\/pro","KR_PRIVACY_HOST_STANDBY":"https:\/\/pro.kurogame.xyz\/pro",)"
        R"("KR_PKG_ID":"A1372"})";
    const auto sres = redtide::offline::patch_sdk_config(sdk_in, "http://127.0.0.1:8080/");
    assert(sres.ok);
    assert(sres.replaced_keys == 6);
    assert(sres.json.find(R"("KR_HOST":"http://127.0.0.1:8080")") != std::string::npos);
    assert(sres.json.find(R"("KR_TE_HOST":"http://127.0.0.1:8080/")") != std::string::npos);
    assert(sres.json.find(R"("KR_PRIVACY_HOST":"http://127.0.0.1:8080/pro")") != std::string::npos);
    assert(sres.json.find(R"("KR_PKG_ID":"A1372")") != std::string::npos);

    assert(!redtide::offline::patch_sdk_config(R"({"OTHER":"x"})", "http://127.0.0.1:8080").ok);

    std::vector<uint8_t> not_dex = {'N', 'O', 'P', 'E'};
    const auto dres = redtide::offline::patch_dex_offline_checks(not_dex, "dummy.bin");
    assert(dres.ok && !dres.modified && dres.patch_mask == redtide::offline::kNone);

    std::cout << "OFFLINE_PATCH_TESTS_OK\n";
    return 0;
}
