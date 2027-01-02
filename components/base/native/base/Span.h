/*
 * base/Span.h - the native floor for System.Span<T> / System.ReadOnlySpan<T>.
 *
 * A {pointer, length} view over contiguous memory. The C# surface lives in a
 * [CppName] stub (components/base/Span.cs) that declares the members; this header
 * is the actual definition, where the stub's Span -> ReadOnlySpan conversion is inheritance. It stays
 * native because a T* field and begin()/end() cannot be spelled in C# for an
 * unconstrained T - which is exactly what lets a span hold any element type
 * (no `unmanaged` constraint) yet keep a plain typed pointer here.
 */
#pragma once

#include <cstddef>

template<typename T> struct Span;

// no <type_traits>: the image is built without a C++ library
template<typename T> struct SpanOfChar {};
template<> struct SpanOfChar<char> { typedef int yes; };

template<typename T> struct ReadOnlySpan
{
    T* _ptr;
    size_t _len;

    constexpr ReadOnlySpan() : _ptr(nullptr), _len(0) {}
    ReadOnlySpan(const void* p, size_t n) : _ptr((T*)p), _len(n) {}
    // a `char` array is taken for a string literal (C# `string`): its last element, the terminator, is not text
    template<size_t N, typename U = T, typename = typename SpanOfChar<U>::yes>
    constexpr ReadOnlySpan(const char (&text)[N]) : _ptr((T*)text), _len(N - 1) {}

    static ReadOnlySpan Empty() { return {}; }

    constexpr size_t Length() const { return _len; }
    constexpr bool IsEmpty() const { return _len == 0; }
    constexpr const T& operator[](size_t i) const { return _ptr[i]; }

    // range-for support (C# foreach lowers to a C++ range-for); no C# surface
    const T* begin() const { return _ptr; }
    const T* end() const { return _ptr + _len; }

    ReadOnlySpan Slice(size_t start) const { return ReadOnlySpan(_ptr + start, _len - start); }
    ReadOnlySpan Slice(size_t start, size_t count) const { return ReadOnlySpan(_ptr + start, count); }

    void CopyTo(Span<T> dest) const;
};

template<typename T> struct Span : ReadOnlySpan<T>
{
    constexpr Span() {}
    Span(void* p, size_t n) : ReadOnlySpan<T>(p, n) {}

    static Span Empty() { return {}; }

    constexpr T& operator[](size_t i) const { return this->_ptr[i]; }
    T* begin() const { return this->_ptr; }
    T* end() const { return this->_ptr + this->_len; }

    Span Slice(size_t start) const { return Span(this->_ptr + start, this->_len - start); }
    Span Slice(size_t start, size_t count) const { return Span(this->_ptr + start, count); }

    void Fill(T v) const { for (size_t i = 0; i < this->_len; i++) this->_ptr[i] = v; }
    void Clear() const { for (size_t i = 0; i < this->_len; i++) this->_ptr[i] = T{}; }
};

// C#'s `==` of two strings: the same bytes, and no string (`null`) is not the empty one
constexpr bool _same(ReadOnlySpan<char> a, ReadOnlySpan<char> b)
{
    if (a._len != b._len || !a._ptr != !b._ptr) return false;
    for (size_t i = 0; i < a._len; i++) if (a._ptr[i] != b._ptr[i]) return false;
    return true;
}

template<typename T> inline void ReadOnlySpan<T>::CopyTo(Span<T> dest) const
{
    size_t n = _len < dest._len ? _len : dest._len;
    for (size_t i = 0; i < n; i++) dest._ptr[i] = _ptr[i];
}
