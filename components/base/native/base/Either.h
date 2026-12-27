// What a type parameter's value is reached through (docs/dialect.md, Held): a template body is one text for whatever its argument is.
#pragma once

//! The object, or what the pointer points at: whichever the type parameter was given.
template<typename T> __attribute__((always_inline)) inline constexpr T* _at(T& v) { return __builtin_addressof(v); }
template<typename T> __attribute__((always_inline)) inline constexpr T* _at(T&& v) { return __builtin_addressof(v); }
template<typename T> __attribute__((always_inline)) inline constexpr T* _at(T* v) { return v; }

template<typename T> struct _pointer { enum { is = 0 }; };
template<typename T> struct _pointer<T*> { enum { is = 1 }; };

//! `new T()` of a type parameter: an object made where it stands, and a pointer has none to make.
template<typename T> __attribute__((always_inline)) inline constexpr T _made()
{
    static_assert(!_pointer<T>::is, "new T(): the type parameter is given a pointer (a reference class, a T?), which has no object to make here");
    return T();
}
