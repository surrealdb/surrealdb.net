using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace SurrealDb.Embedded.Internals;

internal static class NativeBindings
{
    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static void DropGcHandle(nint ptr)
    {
        GCHandle.FromIntPtr(ptr).Free();
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe void SuccessCallback(nint ptr, ByteBuffer* value)
    {
        try
        {
            (GCHandle.FromIntPtr(ptr).Target as Action<ByteBuffer>)!.Invoke(*value);
        }
        finally
        {
            // 💡 The action receives a copy of the struct: this pointer is the Rust allocation to release
            NativeMethods.free_u8_buffer(value);
        }
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    public static unsafe void FailureCallback(nint ptr, ByteBuffer* value)
    {
        try
        {
            (GCHandle.FromIntPtr(ptr).Target as Action<ByteBuffer>)!.Invoke(*value);
        }
        finally
        {
            NativeMethods.free_u8_buffer(value);
        }
    }
}
