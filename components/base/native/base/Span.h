/*
 * base/Span.h - the native floor for System.Span<T> / System.ReadOnlySpan<T>.
 *
 * A {pointer, length} view over contiguous memory. The C# surface lives in a
 * [CppName] stub (components/base/Span.cs) that declares the members and the
 * Span : ReadOnlySpan inheritance; this header is the actual definition. It stays
 * native because a T* field and begin()/end() cannot be spelled in C# for an
 * unconstrained T - which is exactly what lets a span hold any element type
 * (no `unmanaged` constraint) yet keep a plain typed pointer here.
 */
#pragma once

#include <cstddef>

template<typename T> struct Span;

template<typename T> struct ReadOnlySpan
{
    T* _ptr;
    size_t _len;

    ReadOnlySpan() : _ptr(nullptr), _len(0) {}
    ReadOnlySpan(const void* p, size_t n) : _ptr((T*)p), _len(n) {}

    // A C string literal is a char view over its N-1 characters, excluding the
    // terminating NUL - this is how the `string` spelling (which lowers to
    // ReadOnlySpan<char>) accepts literals: `foo("x")` and every interpolation
    // literal run land here. Bound to char arrays only, so a real T[] array of
    // some other element type never picks up the wrong (N-1) length.
    template<size_t N> ReadOnlySpan(const char (&s)[N]) : _ptr((T*)s), _len(N - 1) {}

    static ReadOnlySpan Empty() { return {}; }

    size_t Length() const { return _len; }
    bool IsEmpty() const { return _len == 0; }
    const T& operator[](size_t i) const { return _ptr[i]; }

    // range-for support (C# foreach lowers to a C++ range-for); no C# surface
    const T* begin() const { return _ptr; }
    const T* end() const { return _ptr + _len; }

    ReadOnlySpan Slice(size_t start) const { return ReadOnlySpan(_ptr + start, _len - start); }
    ReadOnlySpan Slice(size_t start, size_t count) const { return ReadOnlySpan(_ptr + start, count); }

    void CopyTo(Span<T> dest) const;
};

template<typename T> struct Span : ReadOnlySpan<T>
{
    Span() {}
    Span(void* p, size_t n) : ReadOnlySpan<T>(p, n) {}

    static Span Empty() { return {}; }

    T& operator[](size_t i) const { return this->_ptr[i]; }
    T* begin() const { return this->_ptr; }
    T* end() const { return this->_ptr + this->_len; }

    Span Slice(size_t start) const { return Span(this->_ptr + start, this->_len - start); }
    Span Slice(size_t start, size_t count) const { return Span(this->_ptr + start, count); }

    void Fill(T v) const { for (size_t i = 0; i < this->_len; i++) this->_ptr[i] = v; }
    void Clear() const { for (size_t i = 0; i < this->_len; i++) this->_ptr[i] = T{}; }
};

template<typename T> inline void ReadOnlySpan<T>::CopyTo(Span<T> dest) const
{
    size_t n = _len < dest._len ? _len : dest._len;
    for (size_t i = 0; i < n; i++) dest._ptr[i] = _ptr[i];
}
