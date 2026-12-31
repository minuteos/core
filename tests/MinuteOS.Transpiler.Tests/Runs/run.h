#pragma once

#include <cstdio>

static inline void out_put(long long said) { printf("%lld ", said); }

#include <cstdarg>

static inline int native_clen(const char* s) { int n = 0; while (s[n]) n++; return n; }
static inline int native_cnull(const char* s) { return s ? 0 : 1; }
#define RLITLEN(s) (int)(sizeof(s) - 1)
static inline int native_v2(const char* f, ...) { va_list ap; va_start(ap, f); const char* s = va_arg(ap, const char*); int k = va_arg(ap, int); va_end(ap); return native_clen(s) * 100 + k; }
