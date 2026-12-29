#include <android/log.h>
#include <atomic>
#include <cerrno>
#include <dlfcn.h>
#include <elf.h>
#include <fcntl.h>
#include <jni.h>
#include <link.h>
#include <pthread.h>
#include <signal.h>
#include <stdint.h>
#include <string.h>
#include <sys/mman.h>
#include <sys/system_properties.h>
#include <ucontext.h>
#include <unistd.h>
#include "arm64_hook.hpp"

namespace {

using pcreate_fn = int (*)(pthread_t*, const pthread_attr_t*, void* (*)(void*), void*);
using sys_fn = intptr_t (*)(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t);
using sigaction_fn = int (*)(int, const struct sigaction*, struct sigaction*);
using malloc_fn = void* (*)(size_t);
using free_fn = void (*)(void*);
using calloc_fn = void* (*)(size_t, size_t);
using realloc_fn = void* (*)(void*, size_t);

struct AllocEntry {
    std::atomic<void*> ptr{nullptr};
    std::atomic<size_t> size{0};
    std::atomic<void*> caller{nullptr};
    std::atomic<int> tid{0};
    std::atomic<int> freed{0};
};
constexpr size_t kAllocRingSize = 65536;

struct WrapArg {
    void* (*fn)(void*);
    void* arg;
    volatile pid_t* tid_slot;
};

static void* g_orig = nullptr;
static std::atomic<void*> g_orig_pcreate{nullptr};
static sys_fn g_raw_sys = nullptr;
static volatile pid_t g_vm_tid = 0;
static volatile pid_t g_f6_tid = 0;
static volatile int g_vm_sleep_cnt = 0;
static volatile int g_f6_sleep_cnt = 0;
static volatile int g_seen_vm = 0;
static uintptr_t g_anort_base = 0;
static uintptr_t g_anort_size = 0;
static uintptr_t g_fb0_off = 0;
static uintptr_t g_c_off = 0;
static uintptr_t tail_dbg = 0;
static int g_patched = 0;
static int g_anort_fault_patched = 0;
static int g_anort_fault_search_logged = 0;
static int g_anort_uaf_alloc_patched = 0;
static int g_anort_uaf_write_patched = 0;
static int g_anort_hb_gate_patched = 0;
static int g_anort_fixup_search_logged = 0;
static std::atomic_flag g_anort_patch_lock = ATOMIC_FLAG_INIT;
static std::atomic<int> g_ab_sig{1};
static std::atomic<int> g_ab_fix_anort{1};
static std::atomic<int> g_ab_vm{1};
static std::atomic<int> g_ab_f6{1};
static std::atomic<int> g_ab_nop{2};
static std::atomic<int> g_ab_block_tkill{0};
static std::atomic<int> g_ab_quarantine{0};
static std::atomic<uintptr_t> g_anogs_orig_base{0};
static std::atomic<void*> g_orig_anogs_4b080c{nullptr};
static std::atomic<void*> g_orig_anogs_4b03c0{nullptr};
static std::atomic<unsigned> g_anogs_probe_4b080c_cnt{0};
static std::atomic<unsigned> g_anogs_probe_4b03c0_cnt{0};

using anogs_probe_fn = uintptr_t (*)(uintptr_t, uintptr_t, uintptr_t, uintptr_t);

static int anogs_orig_phdr_cb(struct dl_phdr_info* info, size_t, void*) {
    if (info->dlpi_name && strstr(info->dlpi_name, "libanogs_orig.so")) {
        g_anogs_orig_base.store(static_cast<uintptr_t>(info->dlpi_addr), std::memory_order_release);
        return 1;
    }
    return 0;
}

static uintptr_t hook_anogs_4b080c(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3) {
    if (g_anogs_probe_4b080c_cnt.fetch_add(1, std::memory_order_relaxed) < 64) {
        const uintptr_t lr = reinterpret_cast<uintptr_t>(__builtin_return_address(0));
        const uintptr_t base = g_anogs_orig_base.load(std::memory_order_acquire);
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield",
                            "ANOGS_PROBE 0x4b080c tid=%d lr_rva=0x%lx a0=0x%lx a1=0x%lx",
                            gettid(), static_cast<unsigned long>(lr - base),
                            static_cast<unsigned long>(a0), static_cast<unsigned long>(a1));
    }
    auto orig = reinterpret_cast<anogs_probe_fn>(g_orig_anogs_4b080c.load(std::memory_order_acquire));
    return orig ? orig(a0, a1, a2, a3) : 0;
}

static uintptr_t hook_anogs_4b03c0(uintptr_t a0, uintptr_t a1, uintptr_t a2, uintptr_t a3) {
    if (g_anogs_probe_4b03c0_cnt.fetch_add(1, std::memory_order_relaxed) < 64) {
        const uintptr_t lr = reinterpret_cast<uintptr_t>(__builtin_return_address(0));
        const uintptr_t base = g_anogs_orig_base.load(std::memory_order_acquire);
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield",
                            "ANOGS_PROBE 0x4b03c0 tid=%d lr_rva=0x%lx a0=0x%lx a1=0x%lx",
                            gettid(), static_cast<unsigned long>(lr - base),
                            static_cast<unsigned long>(a0), static_cast<unsigned long>(a1));
    }
    auto orig = reinterpret_cast<anogs_probe_fn>(g_orig_anogs_4b03c0.load(std::memory_order_acquire));
    return orig ? orig(a0, a1, a2, a3) : 0;
}

static void install_anogs_probe_hooks() {
    dl_iterate_phdr(anogs_orig_phdr_cb, nullptr);
    const uintptr_t base = g_anogs_orig_base.load(std::memory_order_acquire);
    if (!base) {
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield", "ANOGS_PROBE libanogs_orig base not found");
        return;
    }
    void* orig1 = nullptr;
    const bool ok1 = redtide::install_inline_hook(reinterpret_cast<void*>(base + 0x4b080c),
                                                  reinterpret_cast<void*>(hook_anogs_4b080c), &orig1);
    if (ok1) g_orig_anogs_4b080c.store(orig1, std::memory_order_release);
    void* orig2 = nullptr;
    const bool ok2 = redtide::install_inline_hook(reinterpret_cast<void*>(base + 0x4b03c0),
                                                  reinterpret_cast<void*>(hook_anogs_4b03c0), &orig2);
    if (ok2) g_orig_anogs_4b03c0.store(orig2, std::memory_order_release);
    __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                        "ANOGS_PROBE installed base=0x%lx 0x4b080c=%d 0x4b03c0=%d",
                        static_cast<unsigned long>(base), ok1 ? 1 : 0, ok2 ? 1 : 0);
}
static std::atomic<void*> g_orig_tgkill{nullptr};
static std::atomic<void*> g_orig_tkill{nullptr};
static std::atomic<void*> g_orig_pthread_kill{nullptr};
static int g_fault_installed = 0;
static std::atomic<void*> g_orig_sigaction{nullptr};
static std::atomic<void*> g_chain_segv{nullptr};
static std::atomic<void*> g_chain_sigbus{nullptr};
static AllocEntry g_alloc_ring[kAllocRingSize];
static std::atomic<uint64_t> g_alloc_cursor{0};
static std::atomic<int> g_alloc_tracking{0};
static std::atomic<void*> g_orig_malloc{nullptr};
static std::atomic<void*> g_orig_free{nullptr};
static std::atomic<void*> g_orig_calloc{nullptr};
static std::atomic<void*> g_orig_realloc{nullptr};
static std::atomic<int> g_guard_mode{0};
static int g_probe_pipe[2] = {-1, -1};
static std::atomic_flag g_probe_lock = ATOMIC_FLAG_INIT;
static constexpr size_t kMaxFaultTids = 16;
static std::atomic<pid_t> g_fault_seen_tids[kMaxFaultTids]{};
static std::atomic<int> g_fault_exiting{0};
static void describe_fault_address(const char* label, uintptr_t addr);

using tgkill_fn = int (*)(int, int, int);
using tkill_fn = int (*)(int, int);
using pkill_fn = int (*)(pthread_t, int);

static void log_signal_sender(const char* via, long target, int sig, const void* caller) {
    Dl_info di{};
    const char* lib = "?";
    unsigned long rva = 0;
    if (caller && dladdr(caller, &di) && di.dli_fbase) {
        lib = di.dli_fname ? di.dli_fname : "?";
        const char* slash = strrchr(lib, '/');
        if (slash) lib = slash + 1;
        rva = static_cast<unsigned long>(reinterpret_cast<uintptr_t>(caller) - reinterpret_cast<uintptr_t>(di.dli_fbase));
    }
    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                        "SIGNAL_SEND via=%s tid=%d target=%ld sig=%d caller=%s+0x%lx",
                        via, gettid(), target, sig, lib, rva);
}

static void resolve_symbol_rva(uintptr_t addr, const char*& out_lib, unsigned long& out_rva) {
    out_lib = "?";
    out_rva = 0;
    Dl_info di{};
    if (addr && dladdr(reinterpret_cast<const void*>(addr), &di) && di.dli_fbase) {
        out_lib = di.dli_fname ? di.dli_fname : "?";
        const char* slash = strrchr(out_lib, '/');
        if (slash) out_lib = slash + 1;
        out_rva = static_cast<unsigned long>(addr - reinterpret_cast<uintptr_t>(di.dli_fbase));
    }
}

static bool safe_read_mem(uintptr_t addr, void* out, size_t n) {
    if (addr < 0x10000ULL || n == 0 || n > 64 || g_probe_pipe[0] < 0 || g_probe_pipe[1] < 0) return false;
    bool acquired = false;
    for (int spin = 0; spin < 200000; ++spin) {
        if (!g_probe_lock.test_and_set(std::memory_order_acquire)) {
            acquired = true;
            break;
        }
    }
    if (!acquired) return false;
    char drain[64];
    while (read(g_probe_pipe[0], drain, sizeof(drain)) > 0) {}
    uintptr_t probe = addr;
    ssize_t wrote = write(g_probe_pipe[1], reinterpret_cast<const void*>(probe), n);
    if (wrote != static_cast<ssize_t>(n) && (addr >> 56) == 0xb4ULL) {
        while (read(g_probe_pipe[0], drain, sizeof(drain)) > 0) {}
        probe = addr & 0x00ffffffffffffffULL;
        wrote = write(g_probe_pipe[1], reinterpret_cast<const void*>(probe), n);
    }
    bool ok = false;
    if (wrote == static_cast<ssize_t>(n)) {
        const ssize_t got = read(g_probe_pipe[0], out, n);
        ok = (got == static_cast<ssize_t>(n));
    } else {
        while (read(g_probe_pipe[0], drain, sizeof(drain)) > 0) {}
    }
    g_probe_lock.clear(std::memory_order_release);
    return ok;
}

static void log_mem_window(const char* label, int tid, uintptr_t addr) {
    if (addr < 0x10000ULL) return;
    const uintptr_t aligned = addr & ~15ULL;
    uint64_t w[8]{};
    const bool lo = safe_read_mem(aligned, w, 32);
    const bool hi = lo && safe_read_mem(aligned + 32, w + 4, 32);
    if (!lo) return;
    if (hi) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                            "FAULT_MEM tid=%d %s=0x%lx [0x%lx]: %016llx %016llx %016llx %016llx | %016llx %016llx %016llx %016llx",
                            tid, label, static_cast<unsigned long>(addr), static_cast<unsigned long>(aligned),
                            static_cast<unsigned long long>(w[0]), static_cast<unsigned long long>(w[1]),
                            static_cast<unsigned long long>(w[2]), static_cast<unsigned long long>(w[3]),
                            static_cast<unsigned long long>(w[4]), static_cast<unsigned long long>(w[5]),
                            static_cast<unsigned long long>(w[6]), static_cast<unsigned long long>(w[7]));
    } else {
        __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                            "FAULT_MEM tid=%d %s=0x%lx [0x%lx]: %016llx %016llx %016llx %016llx",
                            tid, label, static_cast<unsigned long>(addr), static_cast<unsigned long>(aligned),
                            static_cast<unsigned long long>(w[0]), static_cast<unsigned long long>(w[1]),
                            static_cast<unsigned long long>(w[2]), static_cast<unsigned long long>(w[3]));
    }
}

static bool mark_fault_tid_first_time(pid_t tid) {
    for (size_t i = 0; i < kMaxFaultTids; ++i) {
        pid_t expected = 0;
        const pid_t cur = g_fault_seen_tids[i].load(std::memory_order_acquire);
        if (cur == tid) return false;
        if (cur == 0 && g_fault_seen_tids[i].compare_exchange_strong(expected, tid, std::memory_order_acq_rel)) {
            return true;
        }
        if (expected == tid) return false;
    }
    return false;
}

static void fault_handler(int sig, siginfo_t* info, void* ucontext_raw) {
    const pid_t tid = gettid();
    if (!ucontext_raw || !info) _exit(128 + sig);
    if (!mark_fault_tid_first_time(tid)) {
        if (g_ab_quarantine.load(std::memory_order_acquire) == 0) {
            if (g_fault_exiting.exchange(1, std::memory_order_acq_rel) == 0) {
                timespec ts{0, 100000000};
                nanosleep(&ts, nullptr);
                _exit(128 + sig);
            }
            for (;;) {
                timespec ts{1, 0};
                nanosleep(&ts, nullptr);
            }
        }
    }

    auto* uc = reinterpret_cast<ucontext_t*>(ucontext_raw);
    const unsigned long pc = uc->uc_mcontext.pc;
    const unsigned long lr = uc->uc_mcontext.regs[30];
    const unsigned long sp = uc->uc_mcontext.sp;
    const char* lib = "?";
    unsigned long rva = 0;
    resolve_symbol_rva(pc, lib, rva);
    const char* llib = "?";
    unsigned long lrva = 0;
    resolve_symbol_rva(lr, llib, lrva);
    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                        "FIRST_FAULT sig=%d code=%d addr=%p tid=%d pc=0x%lx(%s+0x%lx) lr=0x%lx(%s+0x%lx) sp=0x%lx",
                        sig, info->si_code, info->si_addr, tid, pc, lib, rva, lr, llib, lrva, sp);

    const auto* r = uc->uc_mcontext.regs;
    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                        "FAULT_REGS0 tid=%d x0=%llx x1=%llx x2=%llx x3=%llx x4=%llx x5=%llx x6=%llx x7=%llx x8=%llx x9=%llx",
                        tid,
                        static_cast<unsigned long long>(r[0]), static_cast<unsigned long long>(r[1]),
                        static_cast<unsigned long long>(r[2]), static_cast<unsigned long long>(r[3]),
                        static_cast<unsigned long long>(r[4]), static_cast<unsigned long long>(r[5]),
                        static_cast<unsigned long long>(r[6]), static_cast<unsigned long long>(r[7]),
                        static_cast<unsigned long long>(r[8]), static_cast<unsigned long long>(r[9]));
    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                        "FAULT_REGS1 tid=%d x10=%llx x11=%llx x12=%llx x13=%llx x14=%llx x15=%llx x19=%llx x20=%llx x21=%llx x29=%llx pstate=%llx",
                        tid,
                        static_cast<unsigned long long>(r[10]), static_cast<unsigned long long>(r[11]),
                        static_cast<unsigned long long>(r[12]), static_cast<unsigned long long>(r[13]),
                        static_cast<unsigned long long>(r[14]), static_cast<unsigned long long>(r[15]),
                        static_cast<unsigned long long>(r[19]), static_cast<unsigned long long>(r[20]),
                        static_cast<unsigned long long>(r[21]), static_cast<unsigned long long>(r[29]),
                        static_cast<unsigned long long>(uc->uc_mcontext.pstate));

    uintptr_t fp = static_cast<uintptr_t>(r[29]);
    for (int frame = 0; frame < 8 && fp >= 0x10000ULL && (fp & 7ULL) == 0; ++frame) {
        uint64_t pair[2]{};
        if (!safe_read_mem(fp, pair, sizeof(pair))) break;
        const uintptr_t flr = static_cast<uintptr_t>(pair[1]) & 0x00ffffffffffffffULL;
        const char* flib = "?";
        unsigned long frva = 0;
        resolve_symbol_rva(flr, flib, frva);
        __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                            "FAULT_BT tid=%d #%d fp=0x%lx lr=0x%lx(%s+0x%lx)",
                            tid, frame, static_cast<unsigned long>(fp), static_cast<unsigned long>(flr), flib, frva);
        const uintptr_t next_fp = static_cast<uintptr_t>(pair[0]);
        if (next_fp <= fp || next_fp - fp > 0x100000ULL) break;
        fp = next_fp;
    }

    struct RegCand { const char* name; uintptr_t val; };
    const RegCand cands[] = {
        {"addr", reinterpret_cast<uintptr_t>(info->si_addr)},
        {"x0", static_cast<uintptr_t>(r[0])},
        {"x1", static_cast<uintptr_t>(r[1])},
        {"x8", static_cast<uintptr_t>(r[8])},
        {"x9", static_cast<uintptr_t>(r[9])},
        {"x10", static_cast<uintptr_t>(r[10])},
        {"x12", static_cast<uintptr_t>(r[12])},
        {"x19", static_cast<uintptr_t>(r[19])},
        {"x20", static_cast<uintptr_t>(r[20])},
        {"x21", static_cast<uintptr_t>(r[21])},
        {"sp", static_cast<uintptr_t>(sp)},
    };
    uintptr_t dumped[12]{};
    size_t dumped_cnt = 0;
    for (const auto& c : cands) {
        if (c.val != 0) describe_fault_address(c.name, c.val);
        if (c.val < 0x10000ULL) continue;
        const uintptr_t aligned = c.val & ~15ULL;
        bool dup = false;
        for (size_t j = 0; j < dumped_cnt; ++j) {
            if (dumped[j] == aligned) { dup = true; break; }
        }
        if (dup) continue;
        dumped[dumped_cnt++] = aligned;
        log_mem_window(c.name, tid, c.val);
    }

    // Quarantine: kill only the faulting worker thread (pthread_exit) instead of letting the
    // process die, by rewriting the signal context to resume at pthread_exit(NULL). The main
    // thread is excluded and still goes through the normal chain/SIG_DFL path below, since
    // killing it would leave the process in an unknown state anyway.
    if (g_ab_quarantine.load(std::memory_order_acquire) != 0 && tid != getpid()) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                            "QUARANTINE killing tid=%d in place of process", tid);
        uc->uc_mcontext.pc = reinterpret_cast<unsigned long>(pthread_exit);
        uc->uc_mcontext.regs[0] = 0;
        return;
    }

    // CrashSight installs its own handler after us; chain to whatever it registered so the
    // existing crash-report/tombstone flow still runs, and we only add the first-fault log.
    std::atomic<void*>& chain_slot = (sig == SIGBUS) ? g_chain_sigbus : g_chain_segv;
    if (auto* chained = reinterpret_cast<struct sigaction*>(chain_slot.load(std::memory_order_acquire))) {
        if ((chained->sa_flags & SA_SIGINFO) && chained->sa_sigaction) {
            chained->sa_sigaction(sig, info, ucontext_raw);
            return;
        }
        if (chained->sa_handler && chained->sa_handler != SIG_DFL && chained->sa_handler != SIG_IGN) {
            chained->sa_handler(sig);
            return;
        }
    }
    // Bypass our own sigaction hook: hook_sigaction swallows real syscalls for SIGSEGV/SIGBUS,
    // so signal(sig, SIG_DFL) here would just re-chain to itself and spin forever.
    struct sigaction dfl{};
    dfl.sa_handler = SIG_DFL;
    sigemptyset(&dfl.sa_mask);
    auto real_sigaction = reinterpret_cast<sigaction_fn>(g_orig_sigaction.load(std::memory_order_acquire));
    if (real_sigaction) real_sigaction(sig, &dfl, nullptr);
    else signal(sig, SIG_DFL);
    raise(sig);
}

static int hook_sigaction(int signum, const struct sigaction* act, struct sigaction* oldact) {
    if (g_fault_installed && (signum == SIGSEGV || signum == SIGBUS)) {
        std::atomic<void*>& chain_slot = (signum == SIGBUS) ? g_chain_sigbus : g_chain_segv;
        if (oldact) {
            if (auto* prev = reinterpret_cast<struct sigaction*>(chain_slot.load(std::memory_order_acquire))) {
                *oldact = *prev;
            } else {
                memset(oldact, 0, sizeof(*oldact));
            }
        }
        if (act) {
            chain_slot.store(new struct sigaction(*act), std::memory_order_release);
        }
        return 0;
    }
    auto orig = reinterpret_cast<sigaction_fn>(g_orig_sigaction.load(std::memory_order_acquire));
    return orig ? orig(signum, act, oldact) : -1;
}

using posix_memalign_fn = int (*)(void**, size_t, size_t);

struct GuardSlot {
    uintptr_t user_ptr{0};
    size_t user_size{0};
    uintptr_t alloc_caller{0};
    uintptr_t free_caller{0};
    int alloc_tid{0};
    int free_tid{0};
    uint8_t state{0}; // 0=unused, 1=live, 2=freed(quarantined)
};

struct LargeGuardSlot {
    uintptr_t map_base{0};
    size_t map_bytes{0};
    uintptr_t user_ptr{0};
    size_t user_size{0};
    uintptr_t alloc_caller{0};
    uintptr_t free_caller{0};
    int alloc_tid{0};
    int free_tid{0};
    uint8_t state{0}; // 0=unused, 1=live, 2=freed
};

static constexpr size_t kGuardSlots = 12288;
static std::atomic<int> g_guard_target{0};
static constexpr size_t kLargeSlots = 128;
static constexpr size_t kMinQuarantine = 256;

static std::atomic<void*> g_real_malloc{nullptr};
static std::atomic<void*> g_real_free{nullptr};
static std::atomic<void*> g_real_calloc{nullptr};
static std::atomic<void*> g_real_realloc{nullptr};
static std::atomic<void*> g_real_posix_memalign{nullptr};

static std::atomic_flag g_guard_lock = ATOMIC_FLAG_INIT;
static size_t g_page_size = 4096;
static uintptr_t g_arena_base = 0;
static uintptr_t g_arena_end = 0;
// Keep metadata completely out of the guarded mmap arena so heap corruption cannot clobber it.
static GuardSlot g_guard_slots[kGuardSlots];
static uint32_t g_q_ring[kGuardSlots];
static size_t g_q_head = 0;
static size_t g_q_tail = 0;
static size_t g_q_count = 0;
static size_t g_guard_next_fresh = 0;
static LargeGuardSlot g_large_slots[kLargeSlots];
static size_t g_large_next = 0;

static uint64_t g_stat_allocs = 0;
static uint64_t g_stat_frees = 0;
static uint64_t g_stat_live = 0;
static uint64_t g_stat_large = 0;
static uint64_t g_stat_fallbacks = 0;
static bool g_logged_first_fallback = false;

static void acquire_guard_lock() {
    while (g_guard_lock.test_and_set(std::memory_order_acquire)) {}
}

static void release_guard_lock() {
    g_guard_lock.clear(std::memory_order_release);
}

static bool init_guard_arena() {
    if (g_arena_base) return true;
    long ps = sysconf(_SC_PAGESIZE);
    g_page_size = ps > 0 ? static_cast<size_t>(ps) : 4096U;
    const size_t total = (kGuardSlots * 2U + 1U) * g_page_size;
    void* base = mmap(nullptr, total, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
    if (base == MAP_FAILED) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTideShield", "guard arena mmap(%zu) failed errno=%d", total, errno);
        return false;
    }
    g_arena_base = reinterpret_cast<uintptr_t>(base);
    g_arena_end = g_arena_base + total;
    __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                        "GUARD_ARENA base=0x%lx end=0x%lx slots=%zu page=%zu",
                        static_cast<unsigned long>(g_arena_base),
                        static_cast<unsigned long>(g_arena_end),
                        kGuardSlots, g_page_size);
    return true;
}

static void* guard_alloc_impl(size_t size, size_t alignment, uintptr_t caller) {
    if (alignment < 16U) alignment = 16U;
    const size_t req = size == 0 ? 1U : size;
    const size_t aligned = (req + alignment - 1U) & ~(alignment - 1U);

    if (aligned <= g_page_size && alignment <= g_page_size) {
        acquire_guard_lock();
        if (!g_arena_base && !init_guard_arena()) {
            release_guard_lock();
        } else {
            size_t slot_idx = kGuardSlots;
            if (g_guard_next_fresh < kGuardSlots) {
                slot_idx = g_guard_next_fresh++;
            } else if (g_q_count > kMinQuarantine || g_q_count > 0) {
                slot_idx = g_q_ring[g_q_head];
                g_q_head = (g_q_head + 1U) % kGuardSlots;
                --g_q_count;
            }
            if (slot_idx < kGuardSlots) {
                const uintptr_t data_page = g_arena_base + (2U * slot_idx + 1U) * g_page_size;
                if (mprotect(reinterpret_cast<void*>(data_page), g_page_size, PROT_READ | PROT_WRITE) == 0) {
                    const bool left_align = g_guard_mode.load(std::memory_order_acquire) == 3;
                    const uintptr_t user_ptr = left_align ? data_page : (data_page + g_page_size - aligned);
                    if (!left_align && user_ptr > data_page) {
                        memset(reinterpret_cast<void*>(data_page), 0xA5, user_ptr - data_page);
                    } else if (left_align && aligned < g_page_size) {
                        memset(reinterpret_cast<void*>(data_page + aligned), 0xA5, g_page_size - aligned);
                    }
                    GuardSlot& s = g_guard_slots[slot_idx];
                    s.user_ptr = user_ptr;
                    s.user_size = size;
                    s.alloc_caller = caller;
                    s.free_caller = 0;
                    s.alloc_tid = gettid();
                    s.free_tid = 0;
                    s.state = 1;
                    ++g_stat_allocs;
                    ++g_stat_live;
                    const uint64_t seq = g_stat_allocs;
                    const uint64_t live = g_stat_live;
                    const size_t qcnt = g_q_count;
                    release_guard_lock();
                    if (seq == 1 || (seq <= 16000ULL && (seq % 2000ULL) == 0) || (seq % 50000ULL) == 0) {
                        __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                                            "GUARD_STATS allocs=%llu frees=%llu live=%llu q=%zu large=%llu fb=%llu",
                                            static_cast<unsigned long long>(seq),
                                            static_cast<unsigned long long>(g_stat_frees),
                                            static_cast<unsigned long long>(live),
                                            qcnt,
                                            static_cast<unsigned long long>(g_stat_large),
                                            static_cast<unsigned long long>(g_stat_fallbacks));
                    }
                    return reinterpret_cast<void*>(user_ptr);
                }
                if (g_guard_slots[slot_idx].state == 2) {
                    g_q_ring[g_q_tail] = static_cast<uint32_t>(slot_idx);
                    g_q_tail = (g_q_tail + 1U) % kGuardSlots;
                    ++g_q_count;
                }
            }
            const uint64_t fb = ++g_stat_fallbacks;
            const uint64_t live = g_stat_live;
            const bool log_fb = !g_logged_first_fallback || (fb % 50000ULL) == 0;
            g_logged_first_fallback = true;
            release_guard_lock();
            if (log_fb) {
                __android_log_print(ANDROID_LOG_WARN, "RedTideShield",
                                    "GUARD_FALLBACK fb=%llu size=%zu live=%llu",
                                    static_cast<unsigned long long>(fb), size, static_cast<unsigned long long>(live));
            }
        }
    } else if (aligned <= 1048576U && alignment <= g_page_size) {
        const size_t data_pages = (aligned + g_page_size - 1U) / g_page_size;
        const size_t map_bytes = (data_pages + 1U) * g_page_size;
        void* raw = mmap(nullptr, map_bytes, PROT_NONE, MAP_PRIVATE | MAP_ANONYMOUS, -1, 0);
        if (raw != MAP_FAILED) {
            const uintptr_t base = reinterpret_cast<uintptr_t>(raw);
            const size_t rw_bytes = data_pages * g_page_size;
            if (mprotect(raw, rw_bytes, PROT_READ | PROT_WRITE) == 0) {
                const uintptr_t user_ptr = base + rw_bytes - aligned;
                uintptr_t old_base = 0;
                size_t old_bytes = 0;
                acquire_guard_lock();
                size_t chosen = kLargeSlots;
                for (size_t k = 0; k < kLargeSlots; ++k) {
                    const size_t idx = (g_large_next + k) % kLargeSlots;
                    if (g_large_slots[idx].state == 0) { chosen = idx; break; }
                }
                if (chosen == kLargeSlots) {
                    for (size_t k = 0; k < kLargeSlots; ++k) {
                        const size_t idx = (g_large_next + k) % kLargeSlots;
                        if (g_large_slots[idx].state == 2) { chosen = idx; break; }
                    }
                }
                if (chosen < kLargeSlots) {
                    LargeGuardSlot& ls = g_large_slots[chosen];
                    if (ls.state == 2 && ls.map_base) {
                        old_base = ls.map_base;
                        old_bytes = ls.map_bytes;
                    }
                    ls.map_base = base;
                    ls.map_bytes = map_bytes;
                    ls.user_ptr = user_ptr;
                    ls.user_size = size;
                    ls.alloc_caller = caller;
                    ls.free_caller = 0;
                    ls.alloc_tid = gettid();
                    ls.free_tid = 0;
                    ls.state = 1;
                    g_large_next = (chosen + 1U) % kLargeSlots;
                    ++g_stat_large;
                    release_guard_lock();
                    if (old_base) munmap(reinterpret_cast<void*>(old_base), old_bytes);
                    return reinterpret_cast<void*>(user_ptr);
                }
                release_guard_lock();
            }
            munmap(raw, map_bytes);
        }
    }

    auto real_fn = reinterpret_cast<malloc_fn>(g_real_malloc.load(std::memory_order_acquire));
    return real_fn ? real_fn(size) : nullptr;
}

static bool guard_try_free(void* ptr, uintptr_t caller, bool* was_ours) {
    if (was_ours) *was_ours = false;
    if (!ptr) return true;
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr);
    if (g_arena_base && addr >= g_arena_base && addr < g_arena_end) {
        if (was_ours) *was_ours = true;
        const size_t pg = (addr - g_arena_base) / g_page_size;
        if ((pg & 1U) == 0 || pg >= kGuardSlots * 2U + 1U) {
            const char* clib = "?"; unsigned long crva = 0; resolve_symbol_rva(caller, clib, crva);
            __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                "GUARD_BAD_FREE ptr=%p in guard page caller=%s+0x%lx", ptr, clib, crva);
            return true;
        }
        const size_t idx = (pg - 1U) / 2U;
        const uintptr_t data_page = g_arena_base + pg * g_page_size;
        acquire_guard_lock();
        GuardSlot& s = g_guard_slots[idx];
        if (s.state != 1 || s.user_ptr != addr) {
            const GuardSlot copy = s;
            release_guard_lock();
            const char* clib = "?"; unsigned long crva = 0; resolve_symbol_rva(caller, clib, crva);
            const char* alib = "?"; unsigned long arva = 0; resolve_symbol_rva(copy.alloc_caller, alib, arva);
            const char* flib = "?"; unsigned long frva = 0; resolve_symbol_rva(copy.free_caller, flib, frva);
            __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                "GUARD_DOUBLE_OR_BAD_FREE ptr=%p state=%u expected=0x%lx size=%zu caller=%s+0x%lx alloc=%s+0x%lx(tid=%d) prev_free=%s+0x%lx(tid=%d)",
                                ptr, copy.state, static_cast<unsigned long>(copy.user_ptr), copy.user_size,
                                clib, crva, alib, arva, copy.alloc_tid, flib, frva, copy.free_tid);
            return true;
        }
        const uintptr_t uptr = s.user_ptr;
        const size_t usize = s.user_size;
        const size_t ualigned = ((usize == 0 ? 1U : usize) + 15U) & ~15U;
        if (uptr > data_page) {
            const auto* pad = reinterpret_cast<const uint8_t*>(data_page);
            for (size_t b = 0; b < uptr - data_page; ++b) {
                if (pad[b] != 0xA5) {
                    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                        "GUARD_UNDERFLOW_CANARY ptr=0x%lx size=%zu off=-%zu val=0x%02x",
                                        static_cast<unsigned long>(uptr), usize,
                                        (uptr - data_page) - b, pad[b]);
                    break;
                }
            }
        } else if (ualigned < g_page_size) {
            const auto* pad = reinterpret_cast<const uint8_t*>(data_page + ualigned);
            for (size_t b = 0; b < g_page_size - ualigned; ++b) {
                if (pad[b] != 0xA5) {
                    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                        "GUARD_OVERFLOW_CANARY ptr=0x%lx size=%zu off=+%zu val=0x%02x",
                                        static_cast<unsigned long>(uptr), usize,
                                        ualigned + b, pad[b]);
                    break;
                }
            }
        }
        s.state = 2;
        s.free_caller = caller;
        s.free_tid = gettid();
        // Coalesces back with neighboring guard pages in the kernel when freed & purged.
        mprotect(reinterpret_cast<void*>(data_page), g_page_size, PROT_NONE);
        madvise(reinterpret_cast<void*>(data_page), g_page_size, MADV_DONTNEED);
        g_q_ring[g_q_tail] = static_cast<uint32_t>(idx);
        g_q_tail = (g_q_tail + 1U) % kGuardSlots;
        ++g_q_count;
        ++g_stat_frees;
        if (g_stat_live > 0) --g_stat_live;
        release_guard_lock();
        return true;
    }

    acquire_guard_lock();
    for (size_t i = 0; i < kLargeSlots; ++i) {
        LargeGuardSlot& ls = g_large_slots[i];
        if (ls.state == 0) continue;
        if (ls.user_ptr == addr) {
            if (was_ours) *was_ours = true;
            if (ls.state != 1) {
                const LargeGuardSlot copy = ls;
                release_guard_lock();
                const char* clib = "?"; unsigned long crva = 0; resolve_symbol_rva(caller, clib, crva);
                __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                    "GUARD_LARGE_DOUBLE_FREE ptr=%p size=%zu caller=%s+0x%lx",
                                    ptr, copy.user_size, clib, crva);
                return true;
            }
            ls.state = 2;
            ls.free_caller = caller;
            ls.free_tid = gettid();
            mprotect(reinterpret_cast<void*>(ls.map_base), ls.map_bytes, PROT_NONE);
            madvise(reinterpret_cast<void*>(ls.map_base), ls.map_bytes, MADV_DONTNEED);
            release_guard_lock();
            return true;
        }
    }
    release_guard_lock();
    return false;
}

static bool guard_lookup_size(void* ptr, size_t* out_size) {
    if (!ptr || !out_size) return false;
    const uintptr_t addr = reinterpret_cast<uintptr_t>(ptr);
    if (g_arena_base && addr >= g_arena_base && addr < g_arena_end) {
        const size_t pg = (addr - g_arena_base) / g_page_size;
        if ((pg & 1U) == 1U && pg < kGuardSlots * 2U + 1U) {
            const size_t idx = (pg - 1U) / 2U;
            acquire_guard_lock();
            const bool ok = (g_guard_slots[idx].state == 1 && g_guard_slots[idx].user_ptr == addr);
            if (ok) *out_size = g_guard_slots[idx].user_size;
            release_guard_lock();
            return ok;
        }
        return false;
    }
    acquire_guard_lock();
    for (size_t i = 0; i < kLargeSlots; ++i) {
        if (g_large_slots[i].state == 1 && g_large_slots[i].user_ptr == addr) {
            *out_size = g_large_slots[i].user_size;
            release_guard_lock();
            return true;
        }
    }
    release_guard_lock();
    return false;
}

static void* hook_guard_malloc(size_t size) {
    return guard_alloc_impl(size, 16U, reinterpret_cast<uintptr_t>(__builtin_return_address(0)));
}

static void hook_guard_free(void* ptr) {
    bool ours = false;
    if (guard_try_free(ptr, reinterpret_cast<uintptr_t>(__builtin_return_address(0)), &ours) || ours) return;
    auto real_fn = reinterpret_cast<free_fn>(g_real_free.load(std::memory_order_acquire));
    if (real_fn) real_fn(ptr);
}

static void* hook_guard_calloc(size_t n, size_t size) {
    size_t total = 0;
    if (__builtin_mul_overflow(n, size, &total)) return nullptr;
    void* p = guard_alloc_impl(total, 16U, reinterpret_cast<uintptr_t>(__builtin_return_address(0)));
    if (p && total) memset(p, 0, total);
    return p;
}

static void* guard_realloc_impl(void* ptr, size_t size, bool alloc_target, uintptr_t caller) {
    if (!ptr) {
        if (alloc_target) return guard_alloc_impl(size, 16U, caller);
        auto real_fn = reinterpret_cast<realloc_fn>(g_real_realloc.load(std::memory_order_acquire));
        return real_fn ? real_fn(nullptr, size) : nullptr;
    }
    if (size == 0) {
        bool ours = false;
        if (!guard_try_free(ptr, caller, &ours) && !ours) {
            auto real_free = reinterpret_cast<free_fn>(g_real_free.load(std::memory_order_acquire));
            if (real_free) real_free(ptr);
        }
        return nullptr;
    }
    size_t old_size = 0;
    if (guard_lookup_size(ptr, &old_size)) {
        void* next = nullptr;
        if (alloc_target) {
            next = guard_alloc_impl(size, 16U, caller);
        } else {
            auto real_malloc = reinterpret_cast<malloc_fn>(g_real_malloc.load(std::memory_order_acquire));
            next = real_malloc ? real_malloc(size) : nullptr;
        }
        if (!next) return nullptr;
        const size_t copy_len = old_size < size ? old_size : size;
        if (copy_len) memcpy(next, ptr, copy_len);
        guard_try_free(ptr, caller, nullptr);
        return next;
    }
    auto real_fn = reinterpret_cast<realloc_fn>(g_real_realloc.load(std::memory_order_acquire));
    return real_fn ? real_fn(ptr, size) : nullptr;
}

static void* hook_guard_realloc_target(void* ptr, size_t size) {
    return guard_realloc_impl(ptr, size, true, reinterpret_cast<uintptr_t>(__builtin_return_address(0)));
}

static void* hook_guard_realloc_compat(void* ptr, size_t size) {
    return guard_realloc_impl(ptr, size, false, reinterpret_cast<uintptr_t>(__builtin_return_address(0)));
}

static int hook_guard_posix_memalign(void** memptr, size_t alignment, size_t size) {
    if (!memptr) return EINVAL;
    if (alignment < sizeof(void*) || (alignment & (alignment - 1U)) != 0) return EINVAL;
    const uintptr_t caller = reinterpret_cast<uintptr_t>(__builtin_return_address(0));
    if (alignment <= g_page_size) {
        void* p = guard_alloc_impl(size, alignment, caller);
        if (!p) return ENOMEM;
        *memptr = p;
        return 0;
    }
    auto real_fn = reinterpret_cast<posix_memalign_fn>(g_real_posix_memalign.load(std::memory_order_acquire));
    return real_fn ? real_fn(memptr, alignment, size) : ENOMEM;
}

struct GuardGotPatchCtx {
    int mode;
    int patched_libs;
};

static bool patch_guard_got_slot(void** slot, void* repl) {
    if (!slot || !repl || __atomic_load_n(slot, __ATOMIC_ACQUIRE) == repl) return false;
    long ps = sysconf(_SC_PAGESIZE);
    size_t page_size = ps > 0 ? static_cast<size_t>(ps) : 4096U;
    uintptr_t page = reinterpret_cast<uintptr_t>(slot) & ~(page_size - 1U);
    if (mprotect(reinterpret_cast<void*>(page), page_size, PROT_READ | PROT_WRITE) != 0) return false;
    __atomic_store_n(slot, repl, __ATOMIC_RELEASE);
    return true;
}

static void* lookup_guard_replacement(const char* sym, bool is_alloc_target, int mode) {
    if (strcmp(sym, "free") == 0) return reinterpret_cast<void*>(&hook_guard_free);
    if (strcmp(sym, "realloc") == 0) {
        return reinterpret_cast<void*>(is_alloc_target ? &hook_guard_realloc_target : &hook_guard_realloc_compat);
    }
    if (mode >= 2 && (strcmp(sym, "_ZdlPv") == 0 || strcmp(sym, "_ZdaPv") == 0)) {
        return reinterpret_cast<void*>(&hook_guard_free);
    }
    if (!is_alloc_target) return nullptr;
    if (strcmp(sym, "malloc") == 0) return reinterpret_cast<void*>(&hook_guard_malloc);
    if (strcmp(sym, "calloc") == 0) return reinterpret_cast<void*>(&hook_guard_calloc);
    if (strcmp(sym, "posix_memalign") == 0) return reinterpret_cast<void*>(&hook_guard_posix_memalign);
    if (mode >= 2 && (strcmp(sym, "_Znwm") == 0 || strcmp(sym, "_Znam") == 0)) {
        return reinterpret_cast<void*>(&hook_guard_malloc);
    }
    return nullptr;
}

static uintptr_t g_guard_patched_bases[64]{};
static size_t g_guard_patched_count = 0;

static bool is_guard_base_done(uintptr_t base) {
    for (size_t i = 0; i < g_guard_patched_count; ++i) {
        if (g_guard_patched_bases[i] == base) return true;
    }
    return false;
}

static void mark_guard_base_done(uintptr_t base) {
    if (g_guard_patched_count < 64) {
        g_guard_patched_bases[g_guard_patched_count++] = base;
    }
}

static int guard_phdr_cb(struct dl_phdr_info* info, size_t, void* arg) {
    auto* ctx = reinterpret_cast<GuardGotPatchCtx*>(arg);
    if (!info || !info->dlpi_addr || !info->dlpi_name || !*info->dlpi_name) return 0;
    const char* name = info->dlpi_name;
    const char* slash = strrchr(name, '/');
    const char* base_name = slash ? slash + 1 : name;
    const bool is_anogs_orig = strcmp(base_name, "libanogs_orig.so") == 0;
    const bool is_anort = strcmp(base_name, "libanort.so") == 0 || strcmp(base_name, "libtprt.so") == 0;
    const int tgt = g_guard_target.load(std::memory_order_acquire);
    const bool is_alloc_target = (tgt == 0 && (is_anogs_orig || is_anort)) ||
                                 (tgt == 1 && is_anogs_orig) ||
                                 (tgt == 2 && is_anort);
    // Patch free/realloc across all app /data/app/ libraries to prevent Scudo mismatch on cross-SO frees.
    const bool is_app_so = strstr(name, "/data/app/") != nullptr && strcmp(base_name, "libanogs.so") != 0;
    if (!is_alloc_target && !is_app_so) return 0;
    if (is_guard_base_done(static_cast<uintptr_t>(info->dlpi_addr))) return 0;

    const Elf64_Dyn* dyn = nullptr;
    for (Elf64_Half i = 0; i < info->dlpi_phnum; ++i) {
        if (info->dlpi_phdr[i].p_type == PT_DYNAMIC) {
            dyn = reinterpret_cast<const Elf64_Dyn*>(info->dlpi_addr + info->dlpi_phdr[i].p_vaddr);
            break;
        }
    }
    if (!dyn) return 0;
    const Elf64_Sym* symtab = nullptr;
    const char* strtab = nullptr;
    const Elf64_Rela* jmprel = nullptr;
    size_t pltrelsz = 0;
    Elf64_Xword pltrel = DT_RELA;
    const Elf64_Rela* rela = nullptr;
    size_t relasz = 0;
    auto resolve = [base = static_cast<uintptr_t>(info->dlpi_addr)](Elf64_Addr p) -> uintptr_t {
        return p == 0 ? 0 : (p < base ? base + p : static_cast<uintptr_t>(p));
    };
    for (; dyn->d_tag != DT_NULL; ++dyn) {
        switch (dyn->d_tag) {
            case DT_SYMTAB: symtab = reinterpret_cast<const Elf64_Sym*>(resolve(dyn->d_un.d_ptr)); break;
            case DT_STRTAB: strtab = reinterpret_cast<const char*>(resolve(dyn->d_un.d_ptr)); break;
            case DT_JMPREL: jmprel = reinterpret_cast<const Elf64_Rela*>(resolve(dyn->d_un.d_ptr)); break;
            case DT_PLTRELSZ: pltrelsz = static_cast<size_t>(dyn->d_un.d_val); break;
            case DT_PLTREL: pltrel = dyn->d_un.d_val; break;
            case DT_RELA: rela = reinterpret_cast<const Elf64_Rela*>(resolve(dyn->d_un.d_ptr)); break;
            case DT_RELASZ: relasz = static_cast<size_t>(dyn->d_un.d_val); break;
            default: break;
        }
    }
    if (!symtab || !strtab) return 0;
    int slots_patched = 0;
    auto scan = [&](const Elf64_Rela* table, size_t bytes) {
        if (!table || !bytes) return;
        const size_t n = bytes / sizeof(Elf64_Rela);
        for (size_t i = 0; i < n; ++i) {
            const uint32_t type = ELF64_R_TYPE(table[i].r_info);
            if (type != R_AARCH64_JUMP_SLOT && type != R_AARCH64_GLOB_DAT) continue;
            const uint32_t sym_idx = ELF64_R_SYM(table[i].r_info);
            const char* sym = strtab + symtab[sym_idx].st_name;
            if (!sym || !*sym) continue;
            void* repl = lookup_guard_replacement(sym, is_alloc_target, ctx->mode);
            if (!repl) continue;
            auto** slot = reinterpret_cast<void**>(info->dlpi_addr + table[i].r_offset);
            if (patch_guard_got_slot(slot, repl)) ++slots_patched;
        }
    };
    if (pltrel == DT_RELA) scan(jmprel, pltrelsz);
    scan(rela, relasz);
    mark_guard_base_done(static_cast<uintptr_t>(info->dlpi_addr));
    if (slots_patched > 0 || is_alloc_target) {
        ++ctx->patched_libs;
        __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                            "GUARD_GOT patched lib=%s target=%d slots=%d",
                            base_name, is_alloc_target ? 1 : 0, slots_patched);
    }
    return 0;
}

static void refresh_guard_got_hooks() {
    const int mode = g_guard_mode.load(std::memory_order_acquire);
    if (mode == 0) return;
    static std::atomic_flag refresh_lock = ATOMIC_FLAG_INIT;
    while (refresh_lock.test_and_set(std::memory_order_acquire)) {}
    if (!g_real_malloc.load(std::memory_order_acquire)) {
        g_real_malloc.store(dlsym(RTLD_DEFAULT, "malloc"), std::memory_order_release);
        g_real_free.store(dlsym(RTLD_DEFAULT, "free"), std::memory_order_release);
        g_real_calloc.store(dlsym(RTLD_DEFAULT, "calloc"), std::memory_order_release);
        g_real_realloc.store(dlsym(RTLD_DEFAULT, "realloc"), std::memory_order_release);
        g_real_posix_memalign.store(dlsym(RTLD_DEFAULT, "posix_memalign"), std::memory_order_release);
        init_guard_arena();
    }
    GuardGotPatchCtx ctx{mode, 0};
    dl_iterate_phdr(guard_phdr_cb, &ctx);
    refresh_lock.clear(std::memory_order_release);
}

static void record_alloc(void* ptr, size_t size, void* caller, bool freed) {
    if (!ptr) return;
    const uint64_t idx = g_alloc_cursor.fetch_add(1, std::memory_order_relaxed) % kAllocRingSize;
    AllocEntry& e = g_alloc_ring[idx];
    e.ptr.store(ptr, std::memory_order_relaxed);
    e.size.store(size, std::memory_order_relaxed);
    e.caller.store(caller, std::memory_order_relaxed);
    e.tid.store(gettid(), std::memory_order_relaxed);
    e.freed.store(freed ? 1 : 0, std::memory_order_release);
}

static void* hook_malloc(size_t size) {
    auto orig = reinterpret_cast<malloc_fn>(g_orig_malloc.load(std::memory_order_acquire));
    void* p = orig ? orig(size) : nullptr;
    if (g_alloc_tracking.load(std::memory_order_relaxed)) record_alloc(p, size, __builtin_return_address(0), false);
    return p;
}

static void hook_free(void* ptr) {
    if (g_alloc_tracking.load(std::memory_order_relaxed) && ptr) record_alloc(ptr, 0, __builtin_return_address(0), true);
    auto orig = reinterpret_cast<free_fn>(g_orig_free.load(std::memory_order_acquire));
    if (orig) orig(ptr);
}

static void* hook_calloc(size_t n, size_t size) {
    auto orig = reinterpret_cast<calloc_fn>(g_orig_calloc.load(std::memory_order_acquire));
    void* p = orig ? orig(n, size) : nullptr;
    if (g_alloc_tracking.load(std::memory_order_relaxed)) record_alloc(p, n * size, __builtin_return_address(0), false);
    return p;
}

static void* hook_realloc(void* ptr, size_t size) {
    if (g_alloc_tracking.load(std::memory_order_relaxed) && ptr) record_alloc(ptr, 0, __builtin_return_address(0), true);
    auto orig = reinterpret_cast<realloc_fn>(g_orig_realloc.load(std::memory_order_acquire));
    void* p = orig ? orig(ptr, size) : nullptr;
    if (g_alloc_tracking.load(std::memory_order_relaxed)) record_alloc(p, size, __builtin_return_address(0), false);
    return p;
}

static void install_alloc_tracking() {
    bool ok = true;
    if (void* fn = dlsym(RTLD_DEFAULT, "malloc")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_malloc), &orig)) g_orig_malloc.store(orig, std::memory_order_release);
        else ok = false;
    } else { ok = false; }
    if (void* fn = dlsym(RTLD_DEFAULT, "free")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_free), &orig)) g_orig_free.store(orig, std::memory_order_release);
        else ok = false;
    } else { ok = false; }
    if (void* fn = dlsym(RTLD_DEFAULT, "calloc")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_calloc), &orig)) g_orig_calloc.store(orig, std::memory_order_release);
        else ok = false;
    } else { ok = false; }
    if (void* fn = dlsym(RTLD_DEFAULT, "realloc")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_realloc), &orig)) g_orig_realloc.store(orig, std::memory_order_release);
        else ok = false;
    } else { ok = false; }
    g_alloc_tracking.store(ok ? 1 : 0, std::memory_order_release);
    __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "alloc tracking installed=%d ring=%zu", ok ? 1 : 0, kAllocRingSize);
}

static void describe_guard_slot(const char* label, const char* kind, uintptr_t addr, const GuardSlot& s) {
    const char* alib = "?"; unsigned long arva = 0; resolve_symbol_rva(s.alloc_caller, alib, arva);
    const char* flib = "?"; unsigned long frva = 0; resolve_symbol_rva(s.free_caller, flib, frva);
    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                        "GUARD_HIT %s=%s addr=0x%lx ptr=0x%lx size=%zu state=%u alloc=%s+0x%lx(tid=%d) free=%s+0x%lx(tid=%d)",
                        label, kind, static_cast<unsigned long>(addr),
                        static_cast<unsigned long>(s.user_ptr), s.user_size, s.state,
                        alib, arva, s.alloc_tid, flib, frva, s.free_tid);
}

// Scans guard arena and recent tracked allocations for any pointer/register matching the fault.
static void describe_fault_address(const char* label, uintptr_t addr) {
    const uintptr_t raw = addr & 0x00ffffffffffffffULL;
    if (g_guard_mode.load(std::memory_order_acquire) != 0 && g_arena_base && raw >= g_arena_base && raw < g_arena_end) {
        const size_t pg = (raw - g_arena_base) / g_page_size;
        if ((pg & 1U) == 0) {
            if (pg > 0) {
                const size_t prev_idx = (pg - 2U) / 2U;
                if (prev_idx < kGuardSlots && g_guard_slots[prev_idx].state != 0) {
                    describe_guard_slot(label, "GUARD_AFTER_PREV", raw, g_guard_slots[prev_idx]);
                }
            }
            const size_t next_idx = pg / 2U;
            if (next_idx < kGuardSlots && g_guard_slots[next_idx].state != 0) {
                describe_guard_slot(label, "GUARD_BEFORE_NEXT", raw, g_guard_slots[next_idx]);
            }
        } else {
            const size_t idx = (pg - 1U) / 2U;
            if (idx < kGuardSlots && g_guard_slots[idx].state != 0) {
                const char* kind = g_guard_slots[idx].state == 2 ? "UAF_PAGE" : "LIVE_SLOT";
                describe_guard_slot(label, kind, raw, g_guard_slots[idx]);
            }
        }
        return;
    }
    if (g_guard_mode.load(std::memory_order_acquire) != 0) {
        for (size_t i = 0; i < kLargeSlots; ++i) {
            const LargeGuardSlot& ls = g_large_slots[i];
            if (ls.state != 0 && raw >= ls.map_base && raw < ls.map_base + ls.map_bytes) {
                const char* alib = "?"; unsigned long arva = 0; resolve_symbol_rva(ls.alloc_caller, alib, arva);
                const char* flib = "?"; unsigned long frva = 0; resolve_symbol_rva(ls.free_caller, flib, frva);
                __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                    "GUARD_LARGE_HIT %s addr=0x%lx ptr=0x%lx size=%zu state=%u alloc=%s+0x%lx(tid=%d) free=%s+0x%lx(tid=%d)",
                                    label, static_cast<unsigned long>(raw), static_cast<unsigned long>(ls.user_ptr),
                                    ls.user_size, ls.state, alib, arva, ls.alloc_tid, flib, frva, ls.free_tid);
                return;
            }
        }
    }
    if (!g_alloc_tracking.load(std::memory_order_acquire)) return;
    const uint64_t end = g_alloc_cursor.load(std::memory_order_acquire);
    const uint64_t begin = end > kAllocRingSize ? end - kAllocRingSize : 0;
    for (uint64_t i = end; i-- > begin;) {
        AllocEntry& e = g_alloc_ring[i % kAllocRingSize];
        void* ptr = e.ptr.load(std::memory_order_relaxed);
        const size_t size = e.size.load(std::memory_order_relaxed);
        if (!ptr) continue;
        const auto start = reinterpret_cast<uintptr_t>(ptr);
        const bool in_range = size != 0 && addr >= start && addr < start + size;
        const bool exact_free = size == 0 && addr == start;
        if (!in_range && !exact_free) continue;
        const char* lib = "?";
        unsigned long rva = 0;
        resolve_symbol_rva(reinterpret_cast<uintptr_t>(e.caller.load(std::memory_order_relaxed)), lib, rva);
        __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                            "FAULT_ADDR_OWNER(%s) addr=0x%lx block=0x%lx size=%zu freed=%d op_tid=%d op_caller=%s+0x%lx",
                            label, static_cast<unsigned long>(addr), static_cast<unsigned long>(start), size,
                            e.freed.load(std::memory_order_relaxed), e.tid.load(std::memory_order_relaxed), lib, rva);
        return;
    }
    if (strcmp(label, "addr") == 0) {
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield", "FAULT_ADDR_OWNER addr=0x%lx not found in tracked allocations", static_cast<unsigned long>(addr));
    }
}

static void install_fault_trap() {
    if (g_probe_pipe[0] < 0) {
        if (pipe2(g_probe_pipe, O_CLOEXEC | O_NONBLOCK) != 0) {
            g_probe_pipe[0] = -1;
            g_probe_pipe[1] = -1;
        }
    }
    struct sigaction sa{};
    sa.sa_sigaction = fault_handler;
    sa.sa_flags = SA_SIGINFO | SA_ONSTACK | SA_RESETHAND;
    sigemptyset(&sa.sa_mask);
    sigaction(SIGSEGV, &sa, nullptr);
    sigaction(SIGBUS, &sa, nullptr);
    g_fault_installed = 1;
    if (void* fn = dlsym(RTLD_DEFAULT, "sigaction")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_sigaction), &orig)) {
            g_orig_sigaction.store(orig, std::memory_order_release);
        }
    }
}

static int hook_tgkill(int tgid, int tid, int sig) {
    if (sig == SIGSEGV || sig == SIGBUS || sig == SIGABRT) {
        log_signal_sender("libc_tgkill", tid, sig, __builtin_return_address(0));
        if (g_ab_block_tkill.load(std::memory_order_acquire) != 0 && sig == SIGSEGV) return 0;
    }
    auto orig = reinterpret_cast<tgkill_fn>(g_orig_tgkill.load(std::memory_order_acquire));
    return orig ? orig(tgid, tid, sig) : -1;
}

static int hook_tkill(int tid, int sig) {
    if (sig == SIGSEGV || sig == SIGBUS || sig == SIGABRT) {
        log_signal_sender("libc_tkill", tid, sig, __builtin_return_address(0));
        if (g_ab_block_tkill.load(std::memory_order_acquire) != 0 && sig == SIGSEGV) return 0;
    }
    auto orig = reinterpret_cast<tkill_fn>(g_orig_tkill.load(std::memory_order_acquire));
    return orig ? orig(tid, sig) : -1;
}

static int hook_pthread_kill(pthread_t thread, int sig) {
    if (sig == SIGSEGV || sig == SIGBUS || sig == SIGABRT) {
        log_signal_sender("pthread_kill", static_cast<long>(thread), sig, __builtin_return_address(0));
        if (g_ab_block_tkill.load(std::memory_order_acquire) != 0 && sig == SIGSEGV) return 0;
    }
    auto orig = reinterpret_cast<pkill_fn>(g_orig_pthread_kill.load(std::memory_order_acquire));
    return orig ? orig(thread, sig) : -1;
}

static int read_prop_int(const char* name, int fallback) {
    char value[PROP_VALUE_MAX] = {};
    if (__system_property_get(name, value) <= 0) return fallback;
    if (value[0] >= '0' && value[0] <= '9' && value[1] == 0) return value[0] - '0';
    return fallback;
}

static int phdr_cb(struct dl_phdr_info* info, size_t, void*);
static const uint8_t* find_bytes(const uint8_t* hay, size_t hay_len, const uint8_t* needle, size_t needle_len);

static uint32_t* find_anort_fault_initializer() {
    if (!g_anort_base || g_anort_size < 8 * sizeof(uint32_t)) return nullptr;
    const auto* code = reinterpret_cast<const uint32_t*>(g_anort_base);
    const size_t words = g_anort_size / sizeof(uint32_t);
    uint32_t* match = nullptr;
    for (size_t i = 0; i + 8 <= words; ++i) {
        if (code[i] != 0x528010c0u ||                       // mov w0, #134 (rt_sigaction)
            code[i + 2] != 0xaa1f03e3u ||                  // mov x3, xzr
            code[i + 3] != 0x52800104u ||                  // mov w4, #8
            code[i + 5] != 0xf90003e8u ||                  // str x8, [sp]
            (code[i + 6] & 0xfffffc1fu) != 0xd63f0000u || // blr xN
            (code[i + 7] & 0xff00001fu) != 0x35000000u) continue; // cbnz w0
        if (match) return nullptr;
        match = const_cast<uint32_t*>(code + i + 6);
    }
    return match;
}

static uint32_t* find_anort_uaf_alloc() {
    if (!g_anort_base || g_anort_size < 28 * sizeof(uint32_t)) return nullptr;
    const auto* code = reinterpret_cast<const uint32_t*>(g_anort_base);
    const size_t words = g_anort_size / sizeof(uint32_t);
    uint32_t* match = nullptr;
    for (size_t i = 0; i + 28 <= words; ++i) {
        if (code[i] != 0x52808015u ||      // mov w21, #0x400
            code[i + 1] != 0x52820016u ||  // mov w22, #0x1000
            code[i + 4] != 0xf100829fu ||  // cmp x20, #0x20
            code[i + 15] != 0xf101029fu || // cmp x20, #0x40
            code[i + 22] != 0xf108029fu || // cmp x20, #0x200
            code[i + 24] != 0xa9424ff4u || // ldp x20, x19, [sp, #0x20]
            code[i + 27] != 0xd65f03c0u) { // ret
            continue;
        }
        if (match) return nullptr;
        match = const_cast<uint32_t*>(code + i);
    }
    return match;
}

static uint32_t* find_anort_uaf_corruptor() {
    if (!g_anort_base || g_anort_size < 22 * sizeof(uint32_t)) return nullptr;
    const auto* code = reinterpret_cast<const uint32_t*>(g_anort_base);
    const size_t words = g_anort_size / sizeof(uint32_t);
    uint32_t* match = nullptr;
    for (size_t i = 0; i + 22 <= words; ++i) {
        if (code[i] != 0x5280800au ||      // mov w10, #0x400
            code[i + 1] != 0x5282000bu ||  // mov w11, #0x1000
            code[i + 5] != 0xf100811fu ||  // cmp x8, #0x20
            code[i + 7] != 0x9a8a816fu ||  // csel x15, x11, x10, hi
            code[i + 10] != 0x9b0c3610u || // madd x16, x16, x12, x13
            code[i + 12] != 0xf82d69d0u || // str x16, [x14, x13]
            code[i + 17] != 0xf101011fu || // cmp x8, #0x40
            code[i + 19] != 0xa9417bfdu || // ldp x29, x30, [sp, #0x10]
            code[i + 20] != 0x910083ffu || // add sp, sp, #0x20
            code[i + 21] != 0xd65f03c0u) { // ret
            continue;
        }
        if (match) return nullptr;
        match = const_cast<uint32_t*>(code + i);
    }
    return match;
}

static uint32_t* find_anort_hb_gate() {
    if (!g_anort_base || g_anort_size < 27 * sizeof(uint32_t)) return nullptr;
    const auto* code = reinterpret_cast<const uint32_t*>(g_anort_base);
    const size_t words = g_anort_size / sizeof(uint32_t);
    uint32_t* match = nullptr;
    for (size_t i = 0; i + 27 <= words; ++i) {
        if (code[i] != 0x3940f408u ||      // ldrb w8, [x0, #0x3d]
            code[i + 1] != 0x34000068u ||  // cbz w8, +0xc
            code[i + 2] != 0x52800020u ||  // mov w0, #1
            code[i + 3] != 0xd65f03c0u ||  // ret
            code[i + 19] != 0xf100553fu || // cmp x9, #0x15
            code[i + 21] != 0x2a1f03e0u || // mov w0, wzr
            code[i + 22] != 0x3900f67fu || // strb wzr, [x19, #0x3d]
            code[i + 26] != 0xd65f03c0u) { // ret
            continue;
        }
        if (match) return nullptr;
        match = const_cast<uint32_t*>(code + i + 1);
    }
    return match;
}

static bool patch_anort_insn(uint32_t* target, uint32_t insn, const char* log_prefix) {
    if (!target) return false;
    long page_size = sysconf(_SC_PAGESIZE);
    if (page_size <= 0) page_size = 4096;
    uintptr_t page = reinterpret_cast<uintptr_t>(target) & ~(static_cast<uintptr_t>(page_size) - 1U);
    if (mprotect(reinterpret_cast<void*>(page), static_cast<size_t>(page_size), PROT_READ | PROT_WRITE | PROT_EXEC) != 0) {
        __android_log_print(ANDROID_LOG_ERROR, "RedTideShield", "cannot patch %s", log_prefix);
        return false;
    }
    __atomic_store_n(target, insn, __ATOMIC_RELEASE);
    __builtin___clear_cache(reinterpret_cast<char*>(target), reinterpret_cast<char*>(target + 1));
    if (mprotect(reinterpret_cast<void*>(page), static_cast<size_t>(page_size), PROT_READ | PROT_EXEC) != 0) {
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield", "anort patch page could not be restored RX");
    }
    __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "%s rva=0x%lx",
                        log_prefix, static_cast<unsigned long>(reinterpret_cast<uintptr_t>(target) - g_anort_base));
    return true;
}

static void patch_anort_fault_initializer() {
    if (!g_anort_base) return;
    if (g_anort_patch_lock.test_and_set(std::memory_order_acquire)) return;

    if (g_ab_sig.load(std::memory_order_acquire) != 0 && !g_anort_fault_patched) {
        if (auto* target = find_anort_fault_initializer()) {
            // mov w0, #0; keep initialization and cleanup
            if (patch_anort_insn(target, 0x52800000u, "skipped libanort signal registration call")) {
                g_anort_fault_patched = 1;
            }
        } else if (!g_anort_fault_search_logged) {
            g_anort_fault_search_logged = 1;
            __android_log_print(ANDROID_LOG_WARN, "RedTideShield", "anort signal registration call missing or ambiguous");
        }
    }

    if (g_ab_fix_anort.load(std::memory_order_acquire) != 0) {
        struct FixupSpec {
            int* done;
            uint32_t* (*find)();
            uint32_t insn;
            const char* label;
        };
        const FixupSpec specs[] = {
            // b +0x60 to epilogue: skip alloc+free that leaves dangling g_aco_array+0xf8 pointers
            {&g_anort_uaf_alloc_patched, find_anort_uaf_alloc, 0x14000018u, "patched libanort dangling-alloc loop"},
            // b +0x4c to epilogue: skip UAF write over freed g_aco_array+0xf8 blocks
            {&g_anort_uaf_write_patched, find_anort_uaf_corruptor, 0x14000013u, "patched libanort uaf-write loop"},
            // nop cbz: let offline/paused-VM HB timeout gate return 1 instead of triggering 0xe1d24 + random br
            {&g_anort_hb_gate_patched, find_anort_hb_gate, 0xd503201fu, "patched libanort hb-timeout gate"},
        };
        bool any_missing = false;
        for (const auto& spec : specs) {
            if (*spec.done) continue;
            if (auto* target = spec.find()) {
                if (patch_anort_insn(target, spec.insn, spec.label)) *spec.done = 1;
            } else {
                any_missing = true;
            }
        }
        if (any_missing && !g_anort_fixup_search_logged) {
            g_anort_fixup_search_logged = 1;
            __android_log_print(ANDROID_LOG_WARN, "RedTideShield",
                                "anort stability fixups missing alloc=%d write=%d hb=%d",
                                g_anort_uaf_alloc_patched, g_anort_uaf_write_patched, g_anort_hb_gate_patched);
        }
    }

    g_anort_patch_lock.clear(std::memory_order_release);
}

static const uint8_t* find_bytes(const uint8_t* hay, size_t hay_len, const uint8_t* needle, size_t needle_len) {
    if (!hay || hay_len < needle_len) return nullptr;
    for (size_t i = 0; i + needle_len <= hay_len; ++i) {
        if (memcmp(hay + i, needle, needle_len) == 0) return hay + i;
    }
    return nullptr;
}

static uintptr_t decode_adrp(uintptr_t pc, uint32_t insn) {
    if ((insn & 0x9f000000u) != 0x90000000u) return 0;
    int64_t immlo = (insn >> 29) & 0x3;
    int64_t immhi = (insn >> 5) & 0x7ffff;
    int64_t imm = (immhi << 2) | immlo;
    if (imm & (1LL << 20)) imm |= ~((1LL << 21) - 1);
    return (pc & ~0xfffULL) + static_cast<uintptr_t>(imm << 12);
}

static uintptr_t decode_ldr64_uoff(uint32_t insn) {
    if ((insn & 0xffc00000u) == 0xf9400000u) {
        return static_cast<uintptr_t>((insn >> 10) & 0xfffu) << 3;
    }
    if ((insn & 0xffc00000u) == 0xfd400000u) {
        return static_cast<uintptr_t>((insn >> 10) & 0xfffu) << 3;
    }
    return 0;
}

static uint64_t calc_mask(uint64_t c, uint8_t k) {
    uint64_t mask = 0;
    for (int b = 0; b < 8; ++b) {
        uint8_t byte_c = static_cast<uint8_t>((c >> (b * 8)) & 0xffu);
        mask |= static_cast<uint64_t>(static_cast<uint8_t>(byte_c + k)) << (b * 8);
    }
    return mask;
}

static uint8_t calc_cksum(uint64_t ptr) {
    uint64_t x = ptr ^ (ptr >> 32);
    x ^= (x >> 16);
    x ^= (x >> 8);
    return static_cast<uint8_t>(x & 0xffu);
}

static intptr_t my_syscall(uintptr_t nr, uintptr_t a1, uintptr_t a2, uintptr_t a3, uintptr_t a4, uintptr_t a5, uintptr_t a6) {
    if (nr == 129 || nr == 130 || nr == 131 || nr == 240) {
        const int sig = (nr == 131 || nr == 240) ? static_cast<int>(a3) : static_cast<int>(a2);
        const long target = (nr == 131 || nr == 240) ? static_cast<long>(a2) : static_cast<long>(a1);
        if (sig == SIGSEGV || sig == SIGBUS || sig == SIGABRT) {
            log_signal_sender(nr == 131 ? "raw_tgkill" : (nr == 130 ? "raw_tkill" : "raw_kill"),
                              target, sig, __builtin_return_address(0));
            if (g_ab_block_tkill.load(std::memory_order_acquire) != 0 && sig == SIGSEGV) return 0;
        }
    }
    if (nr == 101) {
        pid_t tid = gettid();
        if (g_vm_tid != 0 && tid == g_vm_tid) {
            if (__atomic_add_fetch(&g_vm_sleep_cnt, 1, __ATOMIC_RELAXED) == 1) {
                __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "VM first nanosleep ab_vm=%d", g_ab_vm.load(std::memory_order_acquire));
            }
            if (g_ab_vm.load(std::memory_order_acquire) != 0) {
                for (;;) sleep(3600);
            }
        }
        if (g_f6_tid != 0 && tid == g_f6_tid) {
            if (__atomic_add_fetch(&g_f6_sleep_cnt, 1, __ATOMIC_RELAXED) == 1) {
                __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "F6 first nanosleep ab_f6=%d", g_ab_f6.load(std::memory_order_acquire));
            }
            if (g_ab_f6.load(std::memory_order_acquire) != 0) {
                for (;;) sleep(3600);
            }
        }
    }
    return g_raw_sys(nr, a1, a2, a3, a4, a5, a6);
}

static void* wrapped_thread_entry(void* p) {
    WrapArg* wa = reinterpret_cast<WrapArg*>(p);
    auto fn = wa->fn;
    void* arg = wa->arg;
    volatile pid_t* slot = wa->tid_slot;
    delete wa;
    *slot = gettid();
    return fn(arg);
}

static void* nop_thread_entry(void*) {
    for (;;) sleep(3600);
    return nullptr;
}

static bool is_vm_vfunc(const void* vfn) {
    static const uint8_t pat[8] = {0x00, 0x20, 0x00, 0xd1, 0xe1, 0x03, 0x1f, 0x2a};
    return vfn && memcmp(vfn, pat, sizeof(pat)) == 0;
}

static bool is_anort_status_monitor_vfn(const void* vfn) {
    if (!vfn || !g_anort_base || g_anort_size < 5 * sizeof(uint32_t)) return false;
    Dl_info image{};
    if (!dladdr(vfn, &image) || !image.dli_fname || !strstr(image.dli_fname, "libanort.so") ||
        reinterpret_cast<uintptr_t>(image.dli_fbase) != g_anort_base) return false;
    const uintptr_t address = reinterpret_cast<uintptr_t>(vfn);
    if (address < g_anort_base || address - g_anort_base > g_anort_size - 2 * sizeof(uint32_t)) return false;
    const auto* code = reinterpret_cast<const uint32_t*>(address);
    if (code[0] != 0xd1002000u || (code[1] & 0xfc000000u) != 0x14000000u) return false;

    int64_t branch_words = code[1] & 0x03ffffffu;
    if (branch_words & 0x02000000) branch_words -= 0x04000000;
    const intptr_t target = static_cast<intptr_t>(address) + sizeof(uint32_t) + branch_words * sizeof(uint32_t);
    if (target < static_cast<intptr_t>(g_anort_base) ||
        static_cast<uintptr_t>(target) - g_anort_base > g_anort_size - 5 * sizeof(uint32_t)) return false;

    static constexpr uint32_t polling_worker_prologue[] = {
        0xd10443ffu, 0xa90e7bfdu, 0xa90f57fcu, 0xa9104ff4u, 0x910383fdu
    };
    return memcmp(reinterpret_cast<const void*>(target), polling_worker_prologue,
                  sizeof(polling_worker_prologue)) == 0;
}

static int hook_pcreate(pthread_t* t, const pthread_attr_t* a, void* (*fn)(void*), void* arg) {
    auto original = reinterpret_cast<pcreate_fn>(g_orig_pcreate.load(std::memory_order_acquire));
    if (!original) return EAGAIN;
    Dl_info di = {};
    dladdr(reinterpret_cast<void*>(fn), &di);
    if (di.dli_fname && (strstr(di.dli_fname, "libanort.so") || strstr(di.dli_fname, "libtprt.so")) && arg) {
        // anort's own init/early worker threads call pthread_create on the caller's thread
        // (observed to be the app main thread before SplashActivity even starts); scanning
        // libanort.so here synchronously blew through Android's startup-ANR window. watch_thread
        // already repeats this same dl_iterate_phdr/patch/refresh sequence every 1ms in the
        // background, so just let it catch up instead of doing it inline here.
        refresh_guard_got_hooks();
        uintptr_t vt = *reinterpret_cast<uintptr_t*>(arg);
        if (vt > 0x10000 && vt < 0x800000000000ULL) {
            void* vfn = *reinterpret_cast<void**>(vt + 0x10);
            if (is_vm_vfunc(vfn)) {
                __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "VM thread vfn=%p", vfn);
                __atomic_store_n(&g_seen_vm, 1, __ATOMIC_RELEASE);
                WrapArg* wa = new WrapArg{fn, arg, &g_vm_tid};
                return original(t, a, wrapped_thread_entry, wa);
            }
            if (!__atomic_load_n(&g_seen_vm, __ATOMIC_ACQUIRE)) {
                __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "F6 thread vfn=%p", vfn);
                WrapArg* wa = new WrapArg{fn, arg, &g_f6_tid};
                return original(t, a, wrapped_thread_entry, wa);
            }
            const int nop_mode = g_ab_nop.load(std::memory_order_acquire);
            const uintptr_t vfn_addr = reinterpret_cast<uintptr_t>(vfn);
            const unsigned long vfn_rva = (g_anort_base && vfn_addr >= g_anort_base)
                ? static_cast<unsigned long>(vfn_addr - g_anort_base) : 0UL;
            const bool is_e4030 = vfn_rva == 0xe4030UL;
            const bool is_de92c = vfn_rva == 0xde92cUL;
            const bool should_nop =
                nop_mode == 2 ||
                (nop_mode == 1 && is_anort_status_monitor_vfn(vfn)) ||
                (nop_mode == 3 && is_e4030) ||
                (nop_mode == 4 && is_de92c) ||
                (nop_mode == 5 && (is_e4030 || is_de92c));
            if (should_nop) {
                __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "NOP thread vfn=%p rva=0x%lx mode=%d", vfn, vfn_rva, nop_mode);
                return original(t, a, nop_thread_entry, nullptr);
            }
            __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "pass thread vfn=%p rva=0x%lx mode=%d", vfn, vfn_rva, nop_mode);
        }
    }
    return original(t, a, fn, arg);
}

static int phdr_cb(struct dl_phdr_info* info, size_t, void*) {
    if (g_anort_base || !info->dlpi_name) return 0;
    if (strstr(info->dlpi_name, "libanort.so") || strstr(info->dlpi_name, "libtprt.so")) {
        g_anort_base = static_cast<uintptr_t>(info->dlpi_addr);
        uintptr_t text_end = 0;
        for (ElfW(Half) i = 0; i < info->dlpi_phnum; ++i) {
            const auto& ph = info->dlpi_phdr[i];
            if (ph.p_type == PT_LOAD && (ph.p_flags & PF_X)) {
                uintptr_t end = ph.p_vaddr + ph.p_memsz;
                if (end > text_end) text_end = end;
            }
        }
        g_anort_size = text_end;
    }
    return 0;
}

static bool resolve_offsets() {
    if (g_fb0_off && g_c_off) return true;
    const uint8_t* base = reinterpret_cast<const uint8_t*>(g_anort_base);
    size_t scan_len = g_anort_size > 0 ? g_anort_size : 0x150000;

    static const uint8_t tail_pat[16] = {
        0x09, 0x29, 0x40, 0xf9, 0x4a, 0x01, 0x80, 0x52,
        0x29, 0x09, 0x40, 0x92, 0x20, 0x21, 0xaa, 0x9b
    };
    const uint8_t* search = base;
    size_t rem = scan_len;
    while (const uint8_t* tail = find_bytes(search, rem, tail_pat, sizeof(tail_pat))) {
        if (tail >= base + 0x20) {
            uintptr_t tail_va = reinterpret_cast<uintptr_t>(tail);
            for (int back = 4; back <= 0x24; back += 4) {
                uint32_t insn = *reinterpret_cast<const uint32_t*>(tail - back);
                uintptr_t page = decode_adrp(tail_va - back, insn);
                if (page) {
                    uint32_t ldr = *reinterpret_cast<const uint32_t*>(tail - 4);
                    uintptr_t uoff = decode_ldr64_uoff(ldr);
                    if (uoff) {
                        g_fb0_off = (page + uoff) - g_anort_base;
                        tail_dbg = static_cast<uintptr_t>(tail - base);
                        break;
                    }
                }
            }
            if (g_fb0_off) break;
        }
        size_t adv = static_cast<size_t>((tail - search) + 4);
        if (adv >= rem) break;
        search += adv;
        rem -= adv;
    }

    static const uint8_t dec_pat[16] = {
        0xe8, 0x0f, 0x1e, 0xfc, 0xfd, 0x7b, 0x01, 0xa9,
        0xfd, 0x43, 0x00, 0x91, 0x09, 0x20, 0x00, 0x91
    };
    const uint8_t* dec = find_bytes(base, scan_len, dec_pat, sizeof(dec_pat));
    if (dec) {
        uintptr_t dec_va = reinterpret_cast<uintptr_t>(dec);
        uint32_t adrp = *reinterpret_cast<const uint32_t*>(dec + 0x10);
        uint32_t ldr = *reinterpret_cast<const uint32_t*>(dec + 0x18);
        uintptr_t page = decode_adrp(dec_va + 0x10, adrp);
        uintptr_t uoff = decode_ldr64_uoff(ldr);
        if (page && uoff) {
            g_c_off = (page + uoff) - g_anort_base;
        }
    }
    return g_fb0_off != 0 && g_c_off != 0;
}

static void* watch_thread(void*) {
    __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "watch_thread started");
    int logged_res = 0;
    for (;;) {
        if (!g_anort_base) {
            dl_iterate_phdr(phdr_cb, nullptr);
        }
        patch_anort_fault_initializer();
        refresh_guard_got_hooks();
        if (g_anort_base) {
            bool ok = resolve_offsets();
            if (!logged_res) {
                logged_res = 1;
                __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                    "anort base=0x%lx size=0x%lx ok=%d tail=0x%lx fb0=0x%lx c=0x%lx",
                    (unsigned long)g_anort_base, (unsigned long)g_anort_size, ok ? 1 : 0,
                    (unsigned long)(tail_dbg), (unsigned long)g_fb0_off, (unsigned long)g_c_off);
            }
            if (ok) {
            uintptr_t fb0 = *reinterpret_cast<volatile uintptr_t*>(g_anort_base + g_fb0_off);
            if (fb0 > 0x10000) {
                uint64_t idx = *reinterpret_cast<volatile uint64_t*>(fb0 + 0x50) & 7u;
                uint8_t* sl0 = reinterpret_cast<uint8_t*>(fb0 + idx * 10);
                uint64_t enc0 = 0;
                memcpy(&enc0, sl0, 8);
                if (enc0 != 0) {
                    uint64_t c = *reinterpret_cast<const uint64_t*>(g_anort_base + g_c_off);
                    uint64_t orig = enc0 ^ calc_mask(c, sl0[8]);
                    if (orig > 0x10000 && calc_cksum(orig) == sl0[9]) {
                        if (read_prop_int("debug.redtide.probe_fb0", 0) != 0) {
                            uint8_t valid = 0;
                            uint8_t same = 0;
                            for (unsigned s = 0; s < 8; ++s) {
                                const uint8_t* slot = reinterpret_cast<const uint8_t*>(fb0 + s * 10);
                                uint64_t encoded = 0;
                                memcpy(&encoded, slot, sizeof(encoded));
                                const uint64_t decoded = encoded ^ calc_mask(c, slot[8]);
                                if (encoded && decoded > 0x10000 && calc_cksum(decoded) == slot[9]) valid |= 1U << s;
                                if (decoded == orig) same |= 1U << s;
                            }
                            __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                                "FB0_PROBE before index=%llu valid=0x%02x same=0x%02x selected=0x%llx",
                                static_cast<unsigned long long>(idx), valid, same,
                                static_cast<unsigned long long>(orig));
                        }
                        g_raw_sys = reinterpret_cast<sys_fn>(orig);
                        uint64_t target = reinterpret_cast<uint64_t>(&my_syscall);
                        uint8_t ck = calc_cksum(target);
                        uint64_t enc = target ^ calc_mask(c, sl0[8]);
                        memcpy(sl0, &enc, sizeof(enc));
                        sl0[9] = ck;
                        g_patched = 1;
                        __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "patched fb0=0x%lx c=0x%lx",
                            (unsigned long)g_fb0_off, (unsigned long)g_c_off);
                        if (read_prop_int("debug.redtide.probe_fb0", 0) != 0) {
                            uint8_t expected[80];
                            memcpy(expected, reinterpret_cast<const void*>(fb0), sizeof(expected));
                            unsigned seen = 1U << idx;
                            bool changed = false;
                            for (unsigned tick = 1; tick <= 9000; ++tick) {
                                usleep(100000);
                                const uintptr_t current = *reinterpret_cast<volatile uintptr_t*>(g_anort_base + g_fb0_off);
                                if (current != fb0) {
                                    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                        "FB0_PROBE table_changed old=0x%lx new=0x%lx",
                                        static_cast<unsigned long>(fb0), static_cast<unsigned long>(current));
                                    break;
                                }
                                const unsigned selected = *reinterpret_cast<volatile uint64_t*>(fb0 + 0x50) & 7U;
                                if ((seen & (1U << selected)) == 0) {
                                    seen |= 1U << selected;
                                    __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                                        "FB0_PROBE new_index=%u seen=0x%02x", selected, seen);
                                }
                                if (!changed && memcmp(expected, reinterpret_cast<const void*>(fb0), sizeof(expected)) != 0) {
                                    changed = true;
                                    __android_log_print(ANDROID_LOG_ERROR, "RedTideShield",
                                        "FB0_PROBE slot_changed index=%u seen=0x%02x", selected, seen);
                                }
                                if (tick % 300 == 0) {
                                    __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                                        "FB0_PROBE heartbeat seconds=%u index=%u seen=0x%02x changed=%d",
                                        tick / 10, selected, seen, changed ? 1 : 0);
                                }
                            }
                        }
                        break;
                    }
                }
            }
            }
        }
        usleep(1000);
    }
    return nullptr;
}

static void* load_orig() {
    if (g_orig) return g_orig;
    Dl_info info = {};
    if (dladdr(reinterpret_cast<void*>(&load_orig), &info) && info.dli_fname) {
        char path[512];
        strncpy(path, info.dli_fname, sizeof(path) - 1);
        path[sizeof(path) - 1] = 0;
        char* slash = strrchr(path, '/');
        if (slash) {
            const char* base = slash + 1;
            const char* orig_name = (strcmp(base, "libtersafe2.so") == 0) ? "libtersafe2_orig.so" : "libanogs_orig.so";
            strcpy(slash + 1, orig_name);
            g_orig = dlopen(path, RTLD_NOW | RTLD_GLOBAL);
        }
    }
    return g_orig;
}

static uintptr_t fwd_sym(const char* name, uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e, uintptr_t f) {
    void* h = load_orig();
    auto fn = reinterpret_cast<uintptr_t (*)(uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t, uintptr_t)>(
        h ? dlsym(h, name) : nullptr);
    return fn ? fn(a, b, c, d, e, f) : 0;
}

static void load_diagnostic_gadget() {
    Dl_info info{};
    if (!dladdr(reinterpret_cast<void*>(&load_diagnostic_gadget), &info) || !info.dli_fname) {
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield", "Frida library path unavailable");
        return;
    }
    char path[512];
    strncpy(path, info.dli_fname, sizeof(path) - 1);
    path[sizeof(path) - 1] = 0;
    char* slash = strrchr(path, '/');
    constexpr char name[] = "libfrida-gadget.so";
    if (!slash || strlen(name) + 1 > sizeof(path) - static_cast<size_t>(slash + 1 - path)) {
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield", "Frida library path too long");
        return;
    }
    strcpy(slash + 1, name);
    __android_log_print(ANDROID_LOG_INFO, "RedTideShield", "loading diagnostic Frida Gadget");
    if (!dlopen(path, RTLD_NOW | RTLD_LOCAL)) {
        const char* error = dlerror();
        __android_log_print(ANDROID_LOG_WARN, "RedTideShield", "Frida Gadget unavailable: %s",
                            error ? error : "unknown");
    }
}

static void* load_diagnostic_gadget_thread(void*) {
    // Frida Gadget init blocks long enough that ActivityManager's process-start
    // watchdog SIGKILLs the app ("failed to complete startup" ANR); delay past that window.
    timespec ts{10, 0};
    nanosleep(&ts, nullptr);
    load_diagnostic_gadget();
    return nullptr;
}

}  // namespace

extern "C" jint JNI_OnLoad(JavaVM* vm, void* reserved) {
    if (read_prop_int("debug.redtide.first_fault", 0) != 0) install_fault_trap();
    const int ab_sig = read_prop_int("debug.redtide.sig", 1);
    const int ab_vm = read_prop_int("debug.redtide.vm", 1);
    const int ab_f6 = read_prop_int("debug.redtide.f6", 1);
    const int ab_nop = read_prop_int("debug.redtide.nop", 2);
    const int ab_frida = read_prop_int("debug.redtide.frida", 0);
    const int ab_block_tkill = read_prop_int("debug.redtide.block_tkill", 0);
    // Off by default: inline-patching malloc/free/calloc/realloc races with any thread
    // already running inside them (e.g. ART's JIT thread pool), and its diagnostic
    // payoff (FAULT_ADDR_OWNER) has observed almost nothing in practice. Opt in only
    // for a dedicated investigation.
    const int ab_alloc = read_prop_int("debug.redtide.alloc", 0);
    const int ab_guard = read_prop_int("debug.redtide.guard", 0);
    const int ab_guard_target = read_prop_int("debug.redtide.guard_target", 0);
    const int ab_quarantine = read_prop_int("debug.redtide.quarantine", 0);
    const int ab_fix_anort = read_prop_int("debug.redtide.fix_anort", 1);
    g_guard_mode.store(ab_guard, std::memory_order_release);
    g_guard_target.store(ab_guard_target, std::memory_order_release);
    if (ab_alloc != 0) install_alloc_tracking();
    g_ab_quarantine.store(ab_quarantine, std::memory_order_release);
    g_ab_sig.store(ab_sig, std::memory_order_release);
    g_ab_fix_anort.store(ab_fix_anort, std::memory_order_release);
    g_ab_vm.store(ab_vm, std::memory_order_release);
    g_ab_f6.store(ab_f6, std::memory_order_release);
    g_ab_nop.store(ab_nop, std::memory_order_release);
    g_ab_block_tkill.store(ab_block_tkill, std::memory_order_release);
    __android_log_print(ANDROID_LOG_INFO, "RedTideShield",
                        "1.6.4 A/B config sig=%d fix_anort=%d vm=%d f6=%d nop=%d frida=%d block_tkill=%d alloc=%d guard=%d",
                        ab_sig, ab_fix_anort, ab_vm, ab_f6, ab_nop, ab_frida, ab_block_tkill, ab_alloc, ab_guard);
    if (void* fn = dlsym(RTLD_DEFAULT, "tgkill")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_tgkill), &orig)) {
            g_orig_tgkill.store(orig, std::memory_order_release);
        }
    }
    if (void* fn = dlsym(RTLD_DEFAULT, "tkill")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_tkill), &orig)) {
            g_orig_tkill.store(orig, std::memory_order_release);
        }
    }
    if (void* fn = dlsym(RTLD_DEFAULT, "pthread_kill")) {
        void* orig = nullptr;
        if (redtide::install_inline_hook(fn, reinterpret_cast<void*>(hook_pthread_kill), &orig)) {
            g_orig_pthread_kill.store(orig, std::memory_order_release);
        }
    }
    dl_iterate_phdr(phdr_cb, nullptr);
    patch_anort_fault_initializer();
    void* p = dlsym(RTLD_DEFAULT, "pthread_create");
    if (p && redtide::install_inline_hook(p, reinterpret_cast<void*>(hook_pcreate), &g_orig_pcreate)) {
        auto original = reinterpret_cast<pcreate_fn>(g_orig_pcreate.load(std::memory_order_acquire));
        pthread_t th;
        if (original && original(&th, nullptr, watch_thread, nullptr) == 0) {
            pthread_detach(th);
        }
    }
    if (ab_frida == 1) {
        pthread_t fth;
        auto original = reinterpret_cast<pcreate_fn>(g_orig_pcreate.load(std::memory_order_acquire));
        const int started = original ? original(&fth, nullptr, load_diagnostic_gadget_thread, nullptr)
                                     : pthread_create(&fth, nullptr, load_diagnostic_gadget_thread, nullptr);
        if (started == 0) pthread_detach(fth);
    }
    void* h = load_orig();
    refresh_guard_got_hooks();
    if (h && read_prop_int("debug.redtide.probe_anogs", 0) != 0) {
        install_anogs_probe_hooks();
    }
    if (!h) return JNI_VERSION_1_6;
    auto fn = reinterpret_cast<jint (*)(JavaVM*, void*)>(dlsym(h, "JNI_OnLoad"));
    return fn ? fn(vm, reserved) : JNI_VERSION_1_6;
}

#define FWD(name) extern "C" __attribute__((visibility("default"))) uintptr_t name(uintptr_t a, uintptr_t b, uintptr_t c, uintptr_t d, uintptr_t e, uintptr_t f) { \
    return fwd_sym(#name, a, b, c, d, e, f); \
}

FWD(AnoSDKInit)
FWD(AnoSDKInitEx)
FWD(AnoSDKGetReportData)
FWD(AnoSDKGetReportData2)
FWD(AnoSDKGetReportData3)
FWD(AnoSDKGetReportData4)
FWD(AnoSDKDelReportData3)
FWD(AnoSDKDelReportData4)
FWD(AnoSDKOnRecvData)
FWD(AnoSDKOnRecvSignature)
FWD(AnoSDKIoctl)
FWD(AnoSDKIoctlOld)
FWD(AnoSDKSetUserInfo)
FWD(AnoSDKSetUserInfoWithLicense)
FWD(AnoSDKFree)
FWD(AnoSDKForExport)
FWD(AnoSDKOnPause)
FWD(AnoSDKOnResume)
FWD(AnoSDKRegistInfoListener)
FWD(TssSDKInit)
FWD(TssSDKInitEx)
FWD(TssSDKGetReportData)
FWD(TssSDKGetReportData2)
FWD(TssSDKDelReportData)
FWD(TssSDKOnRecvData)
FWD(TssSDKIoctl)
FWD(TssSDKSetUserInfo)
FWD(TssSDKOnPause)
FWD(TssSDKOnResume)
FWD(TssSDKRegistInfoListener)
FWD(tss_sdk_init)
FWD(tss_sdk_ioctl)
FWD(tss_sdk_setuserinfo)
FWD(tss_sdk_setuserinfo_ex)
FWD(tss_sdk_setgamestatus)
FWD(tss_sdk_on_recv_data)
FWD(tss_sdk_get_report_data)
FWD(tss_sdk_del_report_data)
FWD(tp2_sdk_init)
FWD(tp2_sdk_ioctl)
FWD(GetTssExportFunc2)
