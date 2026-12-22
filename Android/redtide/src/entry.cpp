#include "il2cpp_hook.hpp"
#include "plt_hook.hpp"
#include "routing.hpp"

#include <android/log.h>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <dlfcn.h>
#include <jni.h>
#include <mutex>
#include <sys/system_properties.h>
#include <string>

namespace {

using JniOnLoadFn = jint (*)(JavaVM*, void*);

std::once_flag g_init_once;
bool g_routing_enabled = false;

std::string read_file_text(const std::string& path) {
    FILE* f = std::fopen(path.c_str(), "rb");
    if (!f) {
        return {};
    }
    std::string out;
    char buf[1024];
    size_t n = 0;
    while ((n = std::fread(buf, 1, sizeof(buf), f)) > 0) {
        out.append(buf, n);
        if (out.size() > 65536) {
            break;
        }
    }
    std::fclose(f);
    return out;
}

std::string get_files_dir(JNIEnv* env) {
    if (!env) {
        return {};
    }
    jclass at_cls = env->FindClass("android/app/ActivityThread");
    if (!at_cls) {
        env->ExceptionClear();
        return {};
    }
    jmethodID cur_app_m = env->GetStaticMethodID(at_cls, "currentApplication", "()Landroid/app/Application;");
    if (!cur_app_m) {
        env->ExceptionClear();
        return {};
    }
    jobject app = env->CallStaticObjectMethod(at_cls, cur_app_m);
    if (!app) {
        env->ExceptionClear();
        return {};
    }
    jclass ctx_cls = env->GetObjectClass(app);
    jmethodID files_m = env->GetMethodID(ctx_cls, "getFilesDir", "()Ljava/io/File;");
    if (!files_m) {
        env->ExceptionClear();
        return {};
    }
    jobject file_obj = env->CallObjectMethod(app, files_m);
    if (!file_obj) {
        env->ExceptionClear();
        return {};
    }
    jclass file_cls = env->GetObjectClass(file_obj);
    jmethodID path_m = env->GetMethodID(file_cls, "getAbsolutePath", "()Ljava/lang/String;");
    if (!path_m) {
        env->ExceptionClear();
        return {};
    }
    auto jpath = static_cast<jstring>(env->CallObjectMethod(file_obj, path_m));
    if (!jpath) {
        env->ExceptionClear();
        return {};
    }
    const char* chars = env->GetStringUTFChars(jpath, nullptr);
    std::string out = chars ? chars : "";
    if (chars) {
        env->ReleaseStringUTFChars(jpath, chars);
    }
    return out;
}

redtide::Config load_runtime_config(JNIEnv* env) {
    std::string text;
    std::string files_dir = get_files_dir(env);
    if (!files_dir.empty()) {
        text = read_file_text(files_dir + "/red_tide.conf");
    }
    if (text.empty()) {
        if (const char* env_origin = std::getenv("RED_TIDE_ORIGIN")) {
            text = std::string("origin=") + env_origin + "\n";
        }
    }
    return redtide::parse_config(text, read_file_text("/proc/self/cmdline"));
}

std::string sibling_path(const char* name) {
    Dl_info info{};
    if (dladdr(reinterpret_cast<const void*>(&sibling_path), &info) && info.dli_fname) {
        std::string self(info.dli_fname);
        auto slash = self.rfind('/');
        if (slash != std::string::npos) {
            return self.substr(0, slash + 1) + name;
        }
    }
    return name;
}

void init_red_tide(JavaVM* vm) {
    char no_route[PROP_VALUE_MAX] = {};
    if (__system_property_get("debug.redtide.no_route", no_route) > 0 && no_route[0] == '1') {
        __android_log_print(ANDROID_LOG_INFO, "RedTide", "routing disabled by debug.redtide.no_route=1");
        return;
    }
    JNIEnv* env = nullptr;
    if (vm) {
        vm->GetEnv(reinterpret_cast<void**>(&env), JNI_VERSION_1_6);
    }
    auto cfg = load_runtime_config(env);
    if (cfg.region.empty() || cfg.origin.empty()) {
        __android_log_print(ANDROID_LOG_WARN, "RedTide", "Local routing unavailable for this package or origin");
        return;
    }
    __android_log_print(ANDROID_LOG_INFO, "RedTide", "init region=%.*s origin=%s",
                        static_cast<int>(cfg.region.size()), cfg.region.data(), cfg.origin.c_str());
    redtide::set_il2cpp_config(cfg);
    redtide::install_plt_hooks(cfg);
    g_routing_enabled = true;
}

}

extern "C" __attribute__((visibility("default")))
jint JNI_OnLoad(JavaVM* vm, void* reserved) {
    std::call_once(g_init_once, [vm]() { init_red_tide(vm); });
    std::string orig_path = sibling_path("libmain_orig.so");
    void* orig_handle = dlopen(orig_path.c_str(), RTLD_NOW | RTLD_GLOBAL);
    if (!orig_handle) {
        orig_handle = dlopen("libmain_orig.so", RTLD_NOW | RTLD_GLOBAL);
    }
    if (!orig_handle) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "dlopen libmain_orig.so failed: %s", dlerror());
        return JNI_ERR;
    }
    auto orig_on_load = reinterpret_cast<JniOnLoadFn>(dlsym(orig_handle, "JNI_OnLoad"));
    if (!orig_on_load) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "dlsym JNI_OnLoad failed");
        return JNI_VERSION_1_6;
    }
    if (g_routing_enabled) {
        redtide::refresh_plt_hooks();
    }
    return orig_on_load(vm, reserved);
}
