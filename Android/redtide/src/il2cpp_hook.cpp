#include "il2cpp_hook.hpp"
#include "arm64_hook.hpp"
#include "plt_hook.hpp"

#include <android/log.h>
#include <atomic>
#include <cstdint>
#include <cstring>
#include <dlfcn.h>
#include <link.h>
#include <mutex>
#include <string>
#include <sys/mman.h>
#include <unistd.h>

namespace redtide {

namespace {

using Il2CppInitFn = int (*)(const char*);
using Il2CppInitUtf16Fn = int (*)(const uint16_t*);
using DomainGetFn = void* (*)();
using DomainGetAssembliesFn = void** (*)(void*, size_t*);
using DomainAssemblyOpenFn = void* (*)(void*, const char*);
using AssemblyGetImageFn = void* (*)(void*);
using ImageGetNameFn = const char* (*)(void*);
using ClassFromNameFn = void* (*)(void*, const char*, const char*);
using ClassGetMethodFromNameFn = void* (*)(void*, const char*, int);
using MethodGetParamCountFn = uint32_t (*)(void*);
using MethodGetParamFn = void* (*)(void*, uint32_t);
using MethodGetReturnTypeFn = void* (*)(void*);
using MethodGetFlagsFn = uint32_t (*)(void*, uint32_t*);
using TypeGetNameFn = char* (*)(void*);
using Il2CppFreeFn = void (*)(void*);
using StringNewFn = void* (*)(const char*);
using StringCharsFn = const uint16_t* (*)(void*);
using StringLengthFn = int32_t (*)(void*);
using InternalSetUrlFn = void (*)(void*, void*, void*);

Config g_il2_cfg;
std::once_flag g_hook_once;
void* g_il2cpp_handle = nullptr;
Il2CppInitFn g_orig_il2cpp_init = nullptr;
Il2CppInitUtf16Fn g_orig_il2cpp_init_utf16 = nullptr;
std::atomic<void*> g_orig_internal_set_url{nullptr};
StringNewFn g_string_new = nullptr;
StringCharsFn g_string_chars = nullptr;
StringLengthFn g_string_length = nullptr;

std::string utf16_to_utf8(const uint16_t* data, int32_t len) {
    std::string out;
    if (!data || len <= 0 || len > 16384) {
        return out;
    }
    out.reserve(static_cast<size_t>(len));
    for (int32_t i = 0; i < len; ++i) {
        uint32_t cp = data[i];
        if (cp >= 0xD800U && cp <= 0xDBFFU && i + 1 < len) {
            uint32_t low = data[i + 1];
            if (low >= 0xDC00U && low <= 0xDFFFU) {
                cp = 0x10000U + (((cp - 0xD800U) << 10) | (low - 0xDC00U));
                ++i;
            }
        }
        if (cp < 0x80U) {
            out.push_back(static_cast<char>(cp));
        } else if (cp < 0x800U) {
            out.push_back(static_cast<char>(0xC0U | (cp >> 6)));
            out.push_back(static_cast<char>(0x80U | (cp & 0x3FU)));
        } else if (cp < 0x10000U) {
            out.push_back(static_cast<char>(0xE0U | (cp >> 12)));
            out.push_back(static_cast<char>(0x80U | ((cp >> 6) & 0x3FU)));
            out.push_back(static_cast<char>(0x80U | (cp & 0x3FU)));
        } else {
            out.push_back(static_cast<char>(0xF0U | (cp >> 18)));
            out.push_back(static_cast<char>(0x80U | ((cp >> 12) & 0x3FU)));
            out.push_back(static_cast<char>(0x80U | ((cp >> 6) & 0x3FU)));
            out.push_back(static_cast<char>(0x80U | (cp & 0x3FU)));
        }
    }
    return out;
}

std::string read_il2cpp_string(void* str) {
    if (!str || !g_string_chars || !g_string_length) {
        return {};
    }
    int32_t len = g_string_length(str);
    const uint16_t* chars = g_string_chars(str);
    return utf16_to_utf8(chars, len);
}

void hooked_internal_set_url(void* self, void* url_str, void* method_info) {
    void* orig_ptr = g_orig_internal_set_url.load(std::memory_order_acquire);
    if (url_str && g_string_new) {
        std::string orig = read_il2cpp_string(url_str);
        if (!orig.empty()) {
            auto rewritten = rewrite_url(g_il2_cfg, orig);
            if (rewritten.has_value()) {
                void* repl = g_string_new(rewritten->c_str());
                if (repl) {
                    std::string_view route(*rewritten);
                    if (route.starts_with(g_il2_cfg.origin)) route.remove_prefix(g_il2_cfg.origin.size());
                    auto query = route.find_first_of("?#");
                    if (query != std::string_view::npos) route = route.substr(0, query);
                    const int route_size = static_cast<int>(route.size() > 160 ? 160 : route.size());
                    __android_log_print(ANDROID_LOG_INFO, "RedTide",
                                        "Routed Unity request to loopback path=%.*s", route_size, route.data());
                    url_str = repl;
                }
            }
        }
    }
    if (orig_ptr) {
        reinterpret_cast<InternalSetUrlFn>(orig_ptr)(self, url_str, method_info);
    }
}

template <typename T>
bool load_sym(void* h, const char* name, T& out) {
    void* p = dlsym(h, name);
    if (!p) {
        return false;
    }
    out = reinterpret_cast<T>(p);
    return true;
}

bool is_il2cpp_executable_target(void* target, DomainGetFn domain_get) {
    Dl_info api{};
    Dl_info code{};
    if (target == nullptr || !dladdr(reinterpret_cast<void*>(domain_get), &api) ||
        !dladdr(target, &code) || api.dli_fbase != code.dli_fbase) {
        return false;
    }

    struct Candidate {
        uintptr_t module;
        uintptr_t address;
    } candidate{reinterpret_cast<uintptr_t>(code.dli_fbase), reinterpret_cast<uintptr_t>(target)};
    return dl_iterate_phdr([](dl_phdr_info* image, size_t, void* raw) {
        const auto& item = *static_cast<Candidate*>(raw);
        if (image->dlpi_addr != item.module) {
            return 0;
        }
        for (size_t i = 0; i < image->dlpi_phnum; ++i) {
            const auto& segment = image->dlpi_phdr[i];
            if (segment.p_type != PT_LOAD || (segment.p_flags & PF_X) == 0 ||
                (segment.p_flags & PF_W) != 0) {
                continue;
            }
            const auto start = image->dlpi_addr + segment.p_vaddr;
            constexpr size_t patch_size = 4 * sizeof(uint32_t);
            if (item.address >= start && segment.p_memsz >= patch_size &&
                item.address - start <= segment.p_memsz - patch_size &&
                item.address % alignof(uint32_t) == 0) {
                return 1;
            }
        }
        return 0;
    }, &candidate) == 1;
}

bool patch_method_slot_fallback(void* method_info) {
    auto* slot = reinterpret_cast<void**>(method_info);
    void* orig = __atomic_load_n(slot, __ATOMIC_ACQUIRE);
    if (!orig) {
        return false;
    }
    long ps = sysconf(_SC_PAGESIZE);
    size_t page_size = ps > 0 ? static_cast<size_t>(ps) : 4096U;
    uintptr_t page = reinterpret_cast<uintptr_t>(slot) & ~(page_size - 1U);
    if (mprotect(reinterpret_cast<void*>(page), page_size, PROT_READ | PROT_WRITE) != 0) {
        return false;
    }
    g_orig_internal_set_url.store(orig, std::memory_order_release);
    __atomic_store_n(slot, reinterpret_cast<void*>(&hooked_internal_set_url), __ATOMIC_RELEASE);
    return true;
}

void install_unity_web_request_hook(void* il2cpp) {
    if (!il2cpp) {
        il2cpp = dlopen("libil2cpp.so", RTLD_NOLOAD);
    }
    if (!il2cpp) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "libil2cpp handle null");
        return;
    }
    DomainGetFn domain_get = nullptr;
    DomainGetAssembliesFn domain_get_assemblies = nullptr;
    DomainAssemblyOpenFn assembly_open = nullptr;
    AssemblyGetImageFn assembly_get_image = nullptr;
    ImageGetNameFn image_get_name = nullptr;
    ClassFromNameFn class_from_name = nullptr;
    ClassGetMethodFromNameFn class_get_method = nullptr;
    MethodGetParamCountFn method_get_param_count = nullptr;
    MethodGetParamFn method_get_param = nullptr;
    MethodGetReturnTypeFn method_get_return_type = nullptr;
    MethodGetFlagsFn method_get_flags = nullptr;
    TypeGetNameFn type_get_name = nullptr;
    Il2CppFreeFn il2cpp_free = nullptr;

    if (!load_sym(il2cpp, "il2cpp_domain_get", domain_get) ||
        !load_sym(il2cpp, "il2cpp_domain_get_assemblies", domain_get_assemblies) ||
        !load_sym(il2cpp, "il2cpp_domain_assembly_open", assembly_open) ||
        !load_sym(il2cpp, "il2cpp_assembly_get_image", assembly_get_image) ||
        !load_sym(il2cpp, "il2cpp_image_get_name", image_get_name) ||
        !load_sym(il2cpp, "il2cpp_class_from_name", class_from_name) ||
        !load_sym(il2cpp, "il2cpp_class_get_method_from_name", class_get_method) ||
        !load_sym(il2cpp, "il2cpp_method_get_param_count", method_get_param_count) ||
        !load_sym(il2cpp, "il2cpp_method_get_param", method_get_param) ||
        !load_sym(il2cpp, "il2cpp_method_get_return_type", method_get_return_type) ||
        !load_sym(il2cpp, "il2cpp_method_get_flags", method_get_flags) ||
        !load_sym(il2cpp, "il2cpp_type_get_name", type_get_name) ||
        !load_sym(il2cpp, "il2cpp_free", il2cpp_free) ||
        !load_sym(il2cpp, "il2cpp_string_new", g_string_new) ||
        !load_sym(il2cpp, "il2cpp_string_chars", g_string_chars) ||
        !load_sym(il2cpp, "il2cpp_string_length", g_string_length)) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "missing il2cpp exports");
        return;
    }

    void* domain = domain_get();
    if (!domain) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "il2cpp_domain_get null");
        return;
    }

    void* image = nullptr;
    void* asm_ptr = assembly_open(domain, "UnityEngine.UnityWebRequestModule.dll");
    if (!asm_ptr) {
        asm_ptr = assembly_open(domain, "UnityEngine.UnityWebRequestModule");
    }
    if (asm_ptr) {
        image = assembly_get_image(asm_ptr);
    }
    if (!image) {
        size_t count = 0;
        void** assemblies = domain_get_assemblies(domain, &count);
        for (size_t i = 0; i < count; ++i) {
            void* img = assembly_get_image(assemblies[i]);
            const char* name = img ? image_get_name(img) : nullptr;
            if (name && (std::strcmp(name, "UnityEngine.UnityWebRequestModule.dll") == 0 ||
                         std::strcmp(name, "UnityEngine.UnityWebRequestModule") == 0)) {
                image = img;
                break;
            }
        }
    }
    if (!image) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "UnityWebRequestModule not found");
        return;
    }

    void* klass = class_from_name(image, "UnityEngine.Networking", "UnityWebRequest");
    if (!klass) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "UnityWebRequest class not found");
        return;
    }
    void* method = class_get_method(klass, "InternalSetUrl", 1);
    if (!method || method_get_param_count(method) != 1) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "InternalSetUrl not found");
        return;
    }
    if ((method_get_flags(method, nullptr) & 0x10U) != 0) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "InternalSetUrl unexpected static");
        return;
    }
    char* p0 = type_get_name(method_get_param(method, 0));
    char* ret = type_get_name(method_get_return_type(method));
    bool sig_ok = p0 && ret && std::strcmp(p0, "System.String") == 0 && std::strcmp(ret, "System.Void") == 0;
    if (p0) il2cpp_free(p0);
    if (ret) il2cpp_free(ret);
    if (!sig_ok) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "InternalSetUrl signature mismatch");
        return;
    }

    void* target = *reinterpret_cast<void**>(method);
    if (!is_il2cpp_executable_target(target, domain_get)) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTide", "InternalSetUrl is outside the expected executable segment");
        return;
    }

    if (install_inline_hook(target, reinterpret_cast<void*>(&hooked_internal_set_url), &g_orig_internal_set_url)) {
        __android_log_print(ANDROID_LOG_INFO, "RedTide", "inline hooked InternalSetUrl @ %p", target);
        return;
    }
    if (patch_method_slot_fallback(method)) {
        __android_log_print(ANDROID_LOG_INFO, "RedTide", "slot hooked InternalSetUrl @ %p", target);
        return;
    }
    __android_log_print(ANDROID_LOG_ERROR, "RedTide", "failed to hook InternalSetUrl @ %p", target);
}

int hooked_il2cpp_init(const char* domain_name) {
    int rc = g_orig_il2cpp_init ? g_orig_il2cpp_init(domain_name) : 0;
    if (rc != 0) {
        std::call_once(g_hook_once, []() {
            refresh_plt_hooks();
            install_unity_web_request_hook(g_il2cpp_handle);
        });
    }
    return rc;
}

int hooked_il2cpp_init_utf16(const uint16_t* domain_name) {
    int rc = g_orig_il2cpp_init_utf16 ? g_orig_il2cpp_init_utf16(domain_name) : 0;
    if (rc != 0) {
        std::call_once(g_hook_once, []() {
            refresh_plt_hooks();
            install_unity_web_request_hook(g_il2cpp_handle);
        });
    }
    return rc;
}

}

void set_il2cpp_config(const Config& cfg) {
    g_il2_cfg = cfg;
}

void* intercept_il2cpp_dlsym(void* handle, const char* symbol, void* real_ptr) {
    if (!symbol || !real_ptr) {
        return real_ptr;
    }
    if (std::strcmp(symbol, "il2cpp_init") == 0) {
        g_il2cpp_handle = handle;
        g_orig_il2cpp_init = reinterpret_cast<Il2CppInitFn>(real_ptr);
        return reinterpret_cast<void*>(&hooked_il2cpp_init);
    }
    if (std::strcmp(symbol, "il2cpp_init_utf16") == 0) {
        g_il2cpp_handle = handle;
        g_orig_il2cpp_init_utf16 = reinterpret_cast<Il2CppInitUtf16Fn>(real_ptr);
        return reinterpret_cast<void*>(&hooked_il2cpp_init_utf16);
    }
    return real_ptr;
}

}
