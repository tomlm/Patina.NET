# Ownership manifest

Teach Patina about any library without touching its source. Add a file ending in `.patina.txt` as an `AdditionalFiles` item:

```xml
<ItemGroup>
  <AdditionalFiles Include="ownership.patina.txt" />
</ItemGroup>
```

Each line is a documentation comment ID followed by facts:

```text
# returns=owned | borrowed | rental
# argN=owns | borrows | releases | releases-rental | owned | owns-unless:<param> | owns-if:<param> | owns-when:true|false
# this=releases
# tracked=true | false
# wrapper=true   (holds nothing of its own beyond what its constructor takes ownership of)
# nocopy=true  (on a generic type or method: never duplicates a value of its type parameters; see PAT026)
# borrowed=<param>[,<param>...]  (on a method: these parameters only borrow, as if declared [Borrowed]; see PAT032)
# nogc=true | false  (on M:, P: or T: lines: allocation-free, so [NoGC] code may call it; see NoGC.md)
T:MyLib.Handle tracked=true
T:MyLib.LineReader wrapper=true
T:MyLib.Collections.Ring`1 nocopy=true
M:MyLib.Pipes.Send``1 nocopy=true
M:MyLib.Native.Open returns=owned
M:MyLib.Native.Close(System.IntPtr) arg0=releases
M:MyLib.Wrapper.#ctor(System.IO.Stream,System.Boolean) arg0=owns-unless:leaveOpen
M:MyLib.Connection.Shutdown this=releases
M:MyLib.Codec.Encode nogc=true
T:MyLib.FastMath nogc=true
```

A `wrapper=true` type built over a value it does not get to own (a `using` local, a borrowed parameter, a field,
or `leaveOpen: true`) is a borrow: `new StreamReader(s).ReadToEnd()` over a `using` stream is clean. The built-in
manifest marks `StreamReader` and `BinaryReader`; writers stay owned, because dropping one loses buffered data.

`argN=owned` on an `out` parameter is `[Owned] out`: the caller owns what the method writes to it (for a method
returning `bool`, only when it returns true): `M:MyLib.Native.TryOpen(System.String,System.IntPtr@) arg1=owned`.

`returns=rental` and `releases-rental` read the same as `returns=owned` and `releases`: a rental is owned, and
returning it to its pool releases it. They stay for readability on pool methods; which pool a rental goes back to is
tracked from the code (PAT011), not from the manifest.

`nocopy=true` marks every type parameter of a generic type or method as if it were declared `[NoCopy]`, so
`[Owned]` (non-copyable) types may be used with it (PAT026). A generic method's ID ends with its arity (``` ``1 ```). The
built-in manifest marks `Span<T>`, `ReadOnlySpan<T>`, `Memory<T>`, `ReadOnlyMemory<T>`, `IMemoryOwner<T>`, `Task<T>`, `ValueTask<T>`, their `FromResult`, the channel
types, `ArrayPool<T>`, `MemoryExtensions.AsSpan`, `MemoryMarshal.GetArrayDataReference` and `Unsafe.Add`.

`nogc=true` says a member makes no GC allocations, so `[NoGC]` code may call it (PAT052). On a `T:` line it covers
every member of the type and its nested types; `nogc=false` on one member excludes it, and a `P:` line covers both
accessors. Members known to allocate (`ToString`, `ToArray`, string building, LINQ) stay reported even under a type
entry. The built-in manifest lists the span-based BCL and the pools; see [NoGC](NoGC.md#manifests).

`borrowed=body,localInit` marks parameters by name, as if each were declared `[Borrowed]`: an arena object (PAT032) may
be passed to them, and a lambda that captures one may be passed to a delegate parameter among them. Naming parameters
lets one entry cover every overload. (`argN=borrows` marks one by position.) The built-in manifest marks
`Parallel.For`, `Parallel.ForEach` and `Parallel.Invoke` (which return only after every call of their delegates),
`List<T>.ForEach`, `Array.ForEach`, `Object.Equals` and `Object.ReferenceEquals`.

An `M:` entry without a parameter list applies to every overload. A parameterless method's own documentation ID has no
parameter list either, so write `M:MyLib.Conn.Close()` to mean that overload alone (it is tried first); `patina
manifest` writes it that way.

`owns-unless:leaveOpen` gives ownership away only when that argument is the constant `false`; a non-constant argument is
treated as an escape, so it never causes a false positive.

User entries override the built-in manifest key by key, and can take a fact back: `this=borrows` undoes a
`this=releases`, and `argN=owns` (or any other `argN=`) replaces a built-in `argN=borrows` or a `borrowed=` name for
that parameter.

PAT900 reports a malformed line, and a member ID whose type is referenced but has no such member (a typo, a renamed
member, an overload that doesn't exist). An ID whose type isn't referenced at all is silent: one manifest may describe
more than one project uses.

## Manifests that ship with libraries

A library (or a separate package that describes one) can carry its manifest, and Patina picks it up from every
referenced assembly with no setup:

- `patina/Foo.patina.txt` at the root of the NuGet package that contains `Foo.dll`: one file for every target framework.
  It is found in whichever folder NuGet restored the package to or from: the global packages folder, or a fallback
  folder such as an offline cache (`$(NuGetPackageFolders)`).
- `Foo.patina.txt` next to `Foo.dll` (a package's `lib/<tfm>/` folder, a plain DLL reference, or a referenced
  project's output), for a library whose facts differ between target frameworks.

```xml
<!-- in the library's .csproj -->
<None Include="MyLib.patina.txt" Pack="true" PackagePath="patina" />
```

A library that references Patina.Annotations needs none of this: its `[Owns]` and `[return: Owned]` attributes are
already in its metadata. Set `PatinaDiscoverManifests=false` to turn discovery off.

## Drafting a manifest: `patina manifest` (experimental)

`patina manifest -o:Foo.patina.txt Foo.dll` reads a compiled library's IL and drafts its manifest: owning
constructors (including `leaveOpen`-style conditions, constructor chaining, helper methods, and wrapped inner
objects), owned versus borrowed returns (a new value, a cached one, a field), release methods (`Close()`), and which
types hold real resources, are wrappers, or release nothing. Every line ends with the evidence for it, for a human to
review:

```text
M:System.IO.StreamReader.#ctor(System.IO.Stream,System.Boolean) arg0=owns    # passes 'stream' to this(...), which stores 'stream' in _stream, which Dispose releases (Close()) only if _closable is true, set from !'leaveOpen', with leaveOpen: false
T:System.IO.MemoryStream tracked=false    # Dispose releases nothing
```

Run over the .NET runtime's own assemblies and compared with the hand-written built-in manifest
(`-compare:bcl.patina.txt`), it reproduces 61% of its facts and contradicts 5 (3 of them deliberate policy, such as
`HttpClient` being untracked). Most of the rest cannot be seen in IL: async methods (compiled into state machines),
runtime intrinsics such as `NativeMemory`, and pool contracts.

```shell
patina manifest -o:MyLib.patina.txt bin/Release/net8.0/MyLib.dll
patina manifest -r:path/to/deps -compare:MyLib.patina.txt MyLib.dll    # check a draft against a reference
```

Options come before the assemblies: `-o` for the output file, `-r` for more reference folders (separated by `;`), and
`-compare` to check the draft against an existing manifest. Ship the reviewed file as described in
[Manifests that ship with libraries](#manifests-that-ship-with-libraries).

Limits: besides what IL can't show (above), abstract and interface members have no IL and are skipped, and a virtual
member's line describes its own implementation, which an override may not share. Releases in a `catch` block are
cleanup after a failure and don't count. Reference assemblies have no IL, so point it at implementation assemblies.

The tool lives in [`src/Patina.Cli`](../src/Patina.Cli) (its command line is
[CShell](https://github.com/tomlm/CShell)'s `Cli`; options come before the assemblies) and is not packaged yet.
