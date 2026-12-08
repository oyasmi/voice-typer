#ifndef VOICETYPER_BRIDGING_HEADER_H
#define VOICETYPER_BRIDGING_HEADER_H

#include <stdint.h>
#include "../../Vendor/onnxruntime/include/onnxruntime_c_api.h"

// 无锁 SPSC 音频环形缓冲所需的 acquire/release 原子原语（兼容 macOS 14.0+ / arm64）。
// 使用 Clang 内建 __atomic_* 原语，在 arm64 上直接生成 ldar/stlr 单条指令，零锁且兼容 Swift 6 导入。
static inline uint64_t vt_atomic_load_acquire_u64(const uint64_t *ptr) {
    return __atomic_load_n(ptr, __ATOMIC_ACQUIRE);
}

static inline uint64_t vt_atomic_load_relaxed_u64(const uint64_t *ptr) {
    return __atomic_load_n(ptr, __ATOMIC_RELAXED);
}

static inline void vt_atomic_store_release_u64(uint64_t *ptr, uint64_t value) {
    __atomic_store_n(ptr, value, __ATOMIC_RELEASE);
}

static inline void vt_atomic_store_relaxed_u64(uint64_t *ptr, uint64_t value) {
    __atomic_store_n(ptr, value, __ATOMIC_RELAXED);
}

#endif
