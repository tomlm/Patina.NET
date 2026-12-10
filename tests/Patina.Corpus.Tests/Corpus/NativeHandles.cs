// OS handles the idiomatic way: a SafeHandle subclass returned from P/Invoke, owned by a wrapper type.
using System;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Patina;

namespace Corpus.Handles;

internal sealed class EventHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public EventHandle()
        : base(ownsHandle: true)
    {
    }

    protected override bool ReleaseHandle() => NativeMethods.CloseHandle(handle);
}

internal static class NativeMethods
{
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern EventHandle CreateEventW(IntPtr attributes, bool manualReset, bool initialState, string? name);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool SetEvent(EventHandle handle);

    [DllImport("kernel32", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr handle);
}

internal sealed class Signal : IDisposable
{
    [Owns] private readonly EventHandle _handle;

    private Signal([Owns] EventHandle handle) => _handle = handle;

    public static Signal Create()
    {
        var handle = NativeMethods.CreateEventW(IntPtr.Zero, manualReset: true, initialState: false, name: null);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            throw new InvalidOperationException("CreateEvent failed");
        }

        return new Signal(Own.Move(handle));
    }

    public void Set() => NativeMethods.SetEvent(_handle);

    public void Dispose() => _handle.Dispose();
}

internal static class Pinning
{
    public static int Checksum(byte[] data)
    {
        var handle = GCHandle.Alloc(data, GCHandleType.Pinned);
        try
        {
            return (int)handle.AddrOfPinnedObject() & 0xFF;
        }
        finally
        {
            handle.Free();
        }
    }
}
