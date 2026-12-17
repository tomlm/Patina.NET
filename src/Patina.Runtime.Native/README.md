[![NuGet](https://img.shields.io/nuget/v/Patina.Runtime.Native.svg)](https://www.nuget.org/packages/Patina.Runtime.Native)

![Logo](https://raw.githubusercontent.com/tomlm/Patina.NET/refs/heads/main/icon.png)

# Patina.Runtime.Native

**Native memory, checked at compile time.** Array pools, object pools and arenas over native memory: each type is its
managed partner from [Patina.Runtime](https://www.nuget.org/packages/Patina.Runtime) with `Native` in front, with the
same methods, checked by the [Patina](https://github.com/tomlm/Patina.NET) ownership analyzer. Nothing they do touches
the GC heap. Use them when code must make no GC allocations at all, or needs memory that never moves.

```shell
dotnet add package Patina.Runtime.Native
dotnet add package Patina.NET        # the analyzer that checks them (recommended)
```

net8.0 and later. NativeAOT and trim compatible, no reflection. Depends on Patina.Runtime.

## What's in it

| Managed | Native | What it is |
| --- | --- | --- |
| `ArrayPool<T>` | `NativeArrayPool<T>` | Fixed-length slots of an unmanaged `T` in one native block; `New(n)` returns an owned `NativeArray<T>`. |
| `ObjectPool<T>` | `NativeObjectPool<T>` | Reused `[NativeObject]` structs, built by their constructors; disposing the handle returns the slot. |
| `Arena` | `NativeArena` | Values and `[NativeObject]` structs in native chunks, freed all at once by `Reset()` or `Dispose()`. |

Also: `[NativeObject]` (structs used like classes, through generated handles), `NativeMemoryManager<T>` (native memory
for `Memory<T>` APIs), and the low-level `NativeHeap`, `INativeAllocator` and `NativeAllocator`.

## Documentation

- [Patina.Runtime.Native](https://github.com/tomlm/Patina.NET/blob/main/docs/NativeMemory.md): the native allocators, the allocator layers, debug guards
- [Native objects](https://github.com/tomlm/Patina.NET/blob/main/docs/NativeObjects.md): `[NativeObject]` structs and their handles
- [Patina.NET](https://github.com/tomlm/Patina.NET): the analyzer and full documentation
