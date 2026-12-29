#pragma once

#include <cstdint>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace redtide::offline {

enum DexPatchFlag : uint32_t {
    kNone = 0,
    kCommonUtilsConnected = 1U << 0,
    kCpNetUtilWifi = 1U << 1,
    kUnityNetworkConnectivity = 1U << 2,
    kUnityNetworkConnectivityNougat = 1U << 3,
    kAllDexPatches = kCommonUtilsConnected | kCpNetUtilWifi |
                     kUnityNetworkConnectivity | kUnityNetworkConnectivityNougat,
};

struct XUrlPatchResult {
    bool ok = false;
    std::vector<uint8_t> bytes;
    std::vector<std::string> original_urls;
    std::string target_url;
    std::string error;
};

struct SdkConfigPatchResult {
    bool ok = false;
    std::string json;
    uint32_t replaced_keys = 0;
    std::string error;
};

struct DexPatchResult {
    bool ok = false;
    bool modified = false;
    uint32_t patch_mask = kNone;
    std::vector<std::string> patched_methods;
    std::string error;
};

XUrlPatchResult patch_xurl_config(std::span<const uint8_t> input, std::string_view server_origin);

SdkConfigPatchResult patch_sdk_config(std::string_view input_json, std::string_view server_origin);

DexPatchResult patch_dex_offline_checks(std::vector<uint8_t>& dex_bytes, std::string_view dex_name);

uint32_t compute_adler32(std::span<const uint8_t> data);
void compute_sha1(std::span<const uint8_t> data, uint8_t out_digest[20]);

}
