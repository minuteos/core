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
