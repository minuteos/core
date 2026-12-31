#pragma once
#include <cstdint>
struct TIM_TypeDef { volatile uint32_t R; };
#define REG_Lo_Pos 0
#define REG_Lo_Msk (0xFFu << REG_Lo_Pos)
#define REG_Hi_Pos 8
#define REG_Hi_Msk (0xFFu << REG_Hi_Pos)
#define MODMASK(reg, mask, val) ((reg) = ((reg) & ~(mask)) | (val))
#define ASSERT(e) ((void)(e))
#define MIN(a, b) ((a) < (b) ? (a) : (b))
struct Box { int Size() const; };
int native_use(int a, int b);
int native_take(int& a, int b);
enum class NE : unsigned char { A = 1, B = 2 };
inline NE operator|(NE a, NE b) { return NE((unsigned char)a | (unsigned char)b); }
inline NE& operator|=(NE& a, NE b) { return a = a | b; }
inline NE operator++(NE& a, int) { NE old = a; a = NE((unsigned char)a + 1); return old; }
typedef unsigned char NPri;
#define NPri_Low 1
enum NPlain { NPlain_A = 1, NPlain_B = 2 };
struct NBox { NE mode; };
extern unsigned g_mode;
struct NReq { unsigned char a, b, c; };
int native_claim(NReq r, int k);
int native_print(const char* f, ...);
struct NPair { unsigned char a, b; };
struct NNest { NPair x, y; };
int native_nest(NNest r);
int native_table(const int* a, int n);
int native_puts(const char* s);
int native_u8(const unsigned char* s);
typedef const char* NStr;
int native_nstr(NStr s);
struct NTag { NTag(const char* s); NTag(); };
NTag operator+(NTag a, const char* s);
#define LITLEN(s) (int)(sizeof(s) - 1)
#define NATIVE_STR "native"
#include <base/Span.h>
int native_view(ReadOnlySpan<char> s);
int native_puti(const char* s, int k);
