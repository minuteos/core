// What the type map gives the .NET library's arithmetic (TypeMap.cs): System.Math, System.Numerics.BitOperations,
// System.BitConverter and Enum.HasFlag, as C# defines them. Nothing here needs a C or C++ library, nor more of libgcc than
// arithmetic on a `float` or a `double` itself does where the core has none.
#pragma once

#include <cstdint>

template<typename T> constexpr T _min(T a, T b) { return b < a ? b : a; }
template<typename T> constexpr T _max(T a, T b) { return a < b ? b : a; }
template<typename T> constexpr T _clamp(T v, T low, T high) { return v < low ? low : high < v ? high : v; }
template<typename T> constexpr T _abs(T v) { return v < 0 ? -v : v; }

// C# hands a NaN on, and counts -0 below +0: of two zeros, the sum of their negatives tells whether one is -0
template<typename T> constexpr T _fmin(T a, T b) { return a != a ? a : b != b ? b : b < a ? b : a < b ? a : a == 0 ? -(-a - b) : a; }
template<typename T> constexpr T _fmax(T a, T b) { return a != a ? a : b != b ? b : a < b ? b : b < a ? a : a == 0 ? a + b : a; }
template<> constexpr float _min<float>(float a, float b) { return _fmin(a, b); }
template<> constexpr double _min<double>(double a, double b) { return _fmin(a, b); }
template<> constexpr float _max<float>(float a, float b) { return _fmax(a, b); }
template<> constexpr double _max<double>(double a, double b) { return _fmax(a, b); }
template<> constexpr float _abs<float>(float v) { return __builtin_fabsf(v); }
template<> constexpr double _abs<double>(double v) { return __builtin_fabs(v); }

// C# counts a zero as all of its bits, where the builtins leave it undefined; a 64-bit count is made of two 32-bit ones, which need no libgcc
constexpr int _clz32(uint32_t v) { return v ? __builtin_clz(v) : 32; }
constexpr int _ctz32(uint32_t v) { return v ? __builtin_ctz(v) : 32; }
constexpr int _pop32(uint32_t v)
{
    v = v - ((v >> 1) & 0x55555555u);
    v = (v & 0x33333333u) + ((v >> 2) & 0x33333333u);
    return (int)((((v + (v >> 4)) & 0x0F0F0F0Fu) * 0x01010101u) >> 24);
}
template<typename T> constexpr int _clz(T v)
{
    return sizeof(T) <= 4 ? _clz32((uint32_t)v) : (uint32_t)((uint64_t)v >> 32) ? _clz32((uint32_t)((uint64_t)v >> 32)) : 32 + _clz32((uint32_t)v);
}
template<typename T> constexpr int _ctz(T v)
{
    return sizeof(T) <= 4 || (uint32_t)v ? _ctz32((uint32_t)v) : 32 + _ctz32((uint32_t)((uint64_t)v >> 32));
}
template<typename T> constexpr int _popcount(T v)
{
    return _pop32((uint32_t)v) + (sizeof(T) <= 4 ? 0 : _pop32((uint32_t)((uint64_t)v >> 32)));
}

// the same bits as another type of the same size; the argument is first what C# made of it
template<typename To, typename From> constexpr To _bits(From v) { return __builtin_bit_cast(To, v); }

// C# throws where the two are not of one enum
template<typename E, typename F> constexpr bool _has(E v, F flag)
{
    return ((unsigned long long)v & (unsigned long long)flag) == (unsigned long long)flag;
}
