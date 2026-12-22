#include "plt_hook.hpp"
#include "il2cpp_hook.hpp"

#include <android/log.h>
#include <cstring>
#include <dlfcn.h>
#include <elf.h>
#include <link.h>
#include <mutex>
#include <sys/mman.h>
#include <unistd.h>

namespace redtide {

namespace {

using DlOpenFn = void* (*)(const char*, int);
using AndroidDlOpenExtFn = void* (*)(const char*, int, const void*);
using DlSymFn = void* (*)(void*, const char*);

std::mutex g_plt_mu;
DlOpenFn g_orig_dlopen = nullptr;
AndroidDlOpenExtFn g_orig_android_dlopen_ext = nullptr;
DlSymFn g_orig_dlsym = nullptr;
thread_local bool g_in_dlopen = false;

bool skip_library(const char* name) {
    const char* base = std::strrchr(name, '/');
    base = base ? base + 1 : name;
    return std::strcmp(base, "libmain_orig.so") != 0 &&
        std::strcmp(base, "libunity.so") != 0 && std::strcmp(base, "libil2cpp.so") != 0;
}

bool is_unity_library(const char* name) {
    if (!name) {
        return false;
    }
    const char* base = std::strrchr(name, '/');
    base = base ? base + 1 : name;
    return std::strcmp(base, "libunity.so") == 0;
}

bool patch_got_slot(void** slot, void* replacement) {
    if (!slot || __atomic_load_n(slot, __ATOMIC_ACQUIRE) == replacement) {
        return false;
    }
    long ps = sysconf(_SC_PAGESIZE);
    size_t page_size = ps > 0 ? static_cast<size_t>(ps) : 4096U;
    uintptr_t page = reinterpret_cast<uintptr_t>(slot) & ~(page_size - 1U);
    if (mprotect(reinterpret_cast<void*>(page), page_size, PROT_READ | PROT_WRITE) != 0) {
        return false;
    }
    __atomic_store_n(slot, replacement, __ATOMIC_RELEASE);
    return true;
}

void* hooked_dlopen(const char* filename, int flags) {
    void* handle = g_orig_dlopen(filename, flags);
    if (handle && !g_in_dlopen) {
        g_in_dlopen = true;
        refresh_plt_hooks();
        g_in_dlopen = false;
    }
    return handle;
}

void* hooked_android_dlopen_ext(const char* filename, int flags, const void* extinfo) {
    void* handle = g_orig_android_dlopen_ext(filename, flags, extinfo);
    if (handle && !g_in_dlopen) {
        g_in_dlopen = true;
        refresh_plt_hooks();
        g_in_dlopen = false;
    }
    return handle;
}

void* hooked_dlsym(void* handle, const char* symbol) {
    void* real_ptr = g_orig_dlsym(handle, symbol);
    return intercept_il2cpp_dlsym(handle, symbol, real_ptr);
}

void* lookup_replacement(const char* sym, bool allow_dlsym) {
    if (std::strcmp(sym, "dlopen") == 0 && g_orig_dlopen) {
        return reinterpret_cast<void*>(&hooked_dlopen);
    }
    if (std::strcmp(sym, "android_dlopen_ext") == 0 && g_orig_android_dlopen_ext) {
        return reinterpret_cast<void*>(&hooked_android_dlopen_ext);
    }
    if (allow_dlsym && std::strcmp(sym, "dlsym") == 0 && g_orig_dlsym) {
        return reinterpret_cast<void*>(&hooked_dlsym);
    }
    return nullptr;
}

void scan_rela(uintptr_t base, const Elf64_Rela* rela, size_t bytes, const Elf64_Sym* symtab, const char* strtab, bool allow_dlsym) {
    if (!rela || !symtab || !strtab || bytes == 0) {
        return;
    }
    size_t count = bytes / sizeof(Elf64_Rela);
    for (size_t i = 0; i < count; ++i) {
        uint32_t type = ELF64_R_TYPE(rela[i].r_info);
        if (type != R_AARCH64_JUMP_SLOT && type != R_AARCH64_GLOB_DAT) {
            continue;
        }
        uint32_t sym_idx = ELF64_R_SYM(rela[i].r_info);
        const char* name = strtab + symtab[sym_idx].st_name;
        if (!name || !*name) {
            continue;
        }
        void* repl = lookup_replacement(name, allow_dlsym);
        if (!repl) {
            continue;
        }
        auto** slot = reinterpret_cast<void**>(base + rela[i].r_offset);
        patch_got_slot(slot, repl);
    }
}

uintptr_t resolve_dyn_ptr(uintptr_t base, Elf64_Addr ptr) {
    if (ptr == 0) {
        return 0;
    }
    return ptr < base ? (base + ptr) : static_cast<uintptr_t>(ptr);
}

int phdr_callback(struct dl_phdr_info* info, size_t, void*) {
    if (!info || info->dlpi_addr == 0 || !info->dlpi_name || !*info->dlpi_name) {
        return 0;
    }
    if (std::strstr(info->dlpi_name, "vdso") != nullptr || skip_library(info->dlpi_name)) {
        return 0;
    }
    const Elf64_Dyn* dyn = nullptr;
    for (Elf64_Half i = 0; i < info->dlpi_phnum; ++i) {
        if (info->dlpi_phdr[i].p_type == PT_DYNAMIC) {
            dyn = reinterpret_cast<const Elf64_Dyn*>(info->dlpi_addr + info->dlpi_phdr[i].p_vaddr);
            break;
        }
    }
    if (!dyn) {
        return 0;
    }
    const Elf64_Sym* symtab = nullptr;
    const char* strtab = nullptr;
    const Elf64_Rela* jmprel = nullptr;
    size_t pltrelsz = 0;
    Elf64_Xword pltrel = DT_RELA;
    const Elf64_Rela* rela = nullptr;
    size_t relasz = 0;
    for (; dyn->d_tag != DT_NULL; ++dyn) {
        switch (dyn->d_tag) {
            case DT_SYMTAB:
                symtab = reinterpret_cast<const Elf64_Sym*>(resolve_dyn_ptr(info->dlpi_addr, dyn->d_un.d_ptr));
                break;
            case DT_STRTAB:
                strtab = reinterpret_cast<const char*>(resolve_dyn_ptr(info->dlpi_addr, dyn->d_un.d_ptr));
                break;
            case DT_JMPREL:
                jmprel = reinterpret_cast<const Elf64_Rela*>(resolve_dyn_ptr(info->dlpi_addr, dyn->d_un.d_ptr));
                break;
            case DT_PLTRELSZ:
                pltrelsz = static_cast<size_t>(dyn->d_un.d_val);
                break;
            case DT_PLTREL:
                pltrel = dyn->d_un.d_val;
                break;
            case DT_RELA:
                rela = reinterpret_cast<const Elf64_Rela*>(resolve_dyn_ptr(info->dlpi_addr, dyn->d_un.d_ptr));
                break;
            case DT_RELASZ:
                relasz = static_cast<size_t>(dyn->d_un.d_val);
                break;
            default:
                break;
        }
    }
    bool allow_dlsym = is_unity_library(info->dlpi_name);
    if (pltrel == DT_RELA) {
        scan_rela(info->dlpi_addr, jmprel, pltrelsz, symtab, strtab, allow_dlsym);
    }
    scan_rela(info->dlpi_addr, rela, relasz, symtab, strtab, allow_dlsym);
    return 0;
}

}

void install_plt_hooks(const Config& cfg) {
    std::lock_guard<std::mutex> lock(g_plt_mu);
    void* libdl_h = dlopen("libdl.so", RTLD_NOLOAD);
    if (libdl_h) {
        g_orig_dlopen = reinterpret_cast<DlOpenFn>(dlsym(libdl_h, "dlopen"));
        g_orig_android_dlopen_ext = reinterpret_cast<AndroidDlOpenExtFn>(dlsym(libdl_h, "android_dlopen_ext"));
        g_orig_dlsym = reinterpret_cast<DlSymFn>(dlsym(libdl_h, "dlsym"));
    }
    dl_iterate_phdr(phdr_callback, nullptr);
    __android_log_print(ANDROID_LOG_INFO, "RedTide", "plt hooks installed origin=%s", cfg.origin.c_str());
}

void refresh_plt_hooks() {
    std::lock_guard<std::mutex> lock(g_plt_mu);
    dl_iterate_phdr(phdr_callback, nullptr);
}

}
