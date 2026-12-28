// What a run gate row says (docs/runs.md): the C++ side of `Out.Put`.
#pragma once
#include <stdio.h>

static inline void out_put(long long said) { printf("%lld\n", said); }
