using MinuteOS.Attributes;

//! Order between code and an interrupt handler that may run between any two of its instructions.
public static class Order
{
    //! What was read or written before this is done before anything after it: the compiler moves nothing across.
    [CppName("_orderBarrier"), Include("base/Order.h")] public static void Barrier() { }
}
