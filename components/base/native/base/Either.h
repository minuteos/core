// What a type parameter's value is reached through (docs/dialect.md, Held): a template body is one text for whatever its argument is.
#pragma once

//! The object, or what the pointer points at: whichever the type parameter was given.
template<typename T> __attribute__((always_inline)) inline constexpr T* _at(T& v) { return __builtin_addressof(v); }
template<typename T> __attribute__((always_inline)) inline constexpr T* _at(T&& v) { return __builtin_addressof(v); }
template<typename T> __attribute__((always_inline)) inline constexpr T* _at(T* v) { return v; }
