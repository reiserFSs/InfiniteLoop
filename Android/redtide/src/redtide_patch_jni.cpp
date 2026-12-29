#include "offline_patch.hpp"

#include <jni.h>

#include <cstdint>
#include <cstring>
#include <span>
#include <string>
#include <string_view>
#include <vector>

namespace {

std::string jstring_to_utf8(JNIEnv* env, jstring input) {
    if (!input) {
        return {};
    }
    const jsize len = env->GetStringUTFLength(input);
    const char* chars = env->GetStringUTFChars(input, nullptr);
    if (!chars) {
        return {};
    }
    std::string out(chars, static_cast<size_t>(len));
    env->ReleaseStringUTFChars(input, chars);
    return out;
}

jbyteArray make_tagged_bytes(JNIEnv* env, uint8_t tag, std::span<const uint8_t> payload) {
    const jsize total = static_cast<jsize>(payload.size() + 1U);
    jbyteArray arr = env->NewByteArray(total);
    if (!arr) {
        return nullptr;
    }
    const jbyte tag_byte = static_cast<jbyte>(tag);
    env->SetByteArrayRegion(arr, 0, 1, &tag_byte);
    if (!payload.empty()) {
        env->SetByteArrayRegion(arr, 1, static_cast<jsize>(payload.size()),
                                reinterpret_cast<const jbyte*>(payload.data()));
    }
    return arr;
}

jbyteArray make_error_bytes(JNIEnv* env, std::string_view message) {
    return make_tagged_bytes(env, 2U,
                             std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(message.data()), message.size()));
}

}

extern "C" JNIEXPORT jbyteArray JNICALL
Java_jp_cradle_link_RedTideOfflinePatch_nativePatchXUrlConfig(JNIEnv* env, jclass, jbyteArray input, jstring origin) {
    if (!input || !origin) {
        return make_error_bytes(env, "Null argument");
    }
    const jsize len = env->GetArrayLength(input);
    if (len <= 0) {
        return make_error_bytes(env, "Empty XUrlPerfixConfig");
    }
    std::vector<uint8_t> buf(static_cast<size_t>(len));
    env->GetByteArrayRegion(input, 0, len, reinterpret_cast<jbyte*>(buf.data()));
    if (env->ExceptionCheck()) {
        env->ExceptionClear();
        return make_error_bytes(env, "Failed to read input array");
    }
    const std::string origin_str = jstring_to_utf8(env, origin);
    const auto res = redtide::offline::patch_xurl_config(buf, origin_str);
    if (!res.ok) {
        return make_error_bytes(env, res.error);
    }
    return make_tagged_bytes(env, 1U, res.bytes);
}

extern "C" JNIEXPORT jbyteArray JNICALL
Java_jp_cradle_link_RedTideOfflinePatch_nativePatchSdkConfig(JNIEnv* env, jclass, jbyteArray input, jstring origin) {
    if (!input || !origin) {
        return make_error_bytes(env, "Null argument");
    }
    const jsize len = env->GetArrayLength(input);
    if (len <= 0) {
        return make_error_bytes(env, "Empty SDK config");
    }
    std::string json(static_cast<size_t>(len), '\0');
    env->GetByteArrayRegion(input, 0, len, reinterpret_cast<jbyte*>(json.data()));
    if (env->ExceptionCheck()) {
        env->ExceptionClear();
        return make_error_bytes(env, "Failed to read SDK config");
    }
    const std::string origin_str = jstring_to_utf8(env, origin);
    const auto res = redtide::offline::patch_sdk_config(json, origin_str);
    if (!res.ok) {
        return make_error_bytes(env, res.error);
    }
    return make_tagged_bytes(env, 1U,
                             std::span<const uint8_t>(reinterpret_cast<const uint8_t*>(res.json.data()),
                                                      res.json.size()));
}

extern "C" JNIEXPORT jbyteArray JNICALL
Java_jp_cradle_link_RedTideOfflinePatch_nativePatchDexOfflineChecks(JNIEnv* env, jclass, jbyteArray dex_input,
                                                                    jstring dex_name) {
    if (!dex_input || !dex_name) {
        return make_error_bytes(env, "Null argument");
    }
    const jsize len = env->GetArrayLength(dex_input);
    if (len <= 0) {
        return make_tagged_bytes(env, 0U, {});
    }
    std::vector<uint8_t> buf(static_cast<size_t>(len));
    env->GetByteArrayRegion(dex_input, 0, len, reinterpret_cast<jbyte*>(buf.data()));
    if (env->ExceptionCheck()) {
        env->ExceptionClear();
        return make_error_bytes(env, "Failed to read DEX bytes");
    }
    const std::string name_str = jstring_to_utf8(env, dex_name);
    const auto res = redtide::offline::patch_dex_offline_checks(buf, name_str);
    if (!res.ok) {
        return make_error_bytes(env, res.error);
    }
    if (!res.modified) {
        return make_tagged_bytes(env, 0U, {});
    }
    return make_tagged_bytes(env, 1U, buf);
}
