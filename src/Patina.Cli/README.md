# patina (command line)

Patina's command-line tools. Not packaged yet; run it from source:

```shell
dotnet run --project src/Patina.Cli -- manifest --help
```

## `patina manifest` (experimental)

Drafts an ownership manifest (`*.patina.txt`) for a compiled library from its IL, for libraries that don't carry
Patina attributes. Every line is an inference with its evidence after `#`: review it before you rely on it.

```shell
patina manifest -o:MyLib.patina.txt bin/Release/net8.0/MyLib.dll
patina manifest -r:path/to/deps -compare:MyLib.patina.txt MyLib.dll    # check a draft against a reference
```

Options come before the assemblies (`-o`, `-r` for more reference folders separated by `;`, `-compare`).

It infers:

- constructors that take ownership of an argument (stored in a field that `Dispose` releases), including
  `leaveOpen`-style conditions, constructor chaining, helper methods, and wrapped inner objects;
- owned versus borrowed returns (a new value, a cached one, a field);
- release methods (`Close()`) and methods that release an argument;
- which types hold real resources, are wrappers over a value they may not own, or release nothing.

```text
M:System.IO.StreamReader.#ctor(System.IO.Stream,System.Boolean) arg0=owns    # passes 'stream' to this(...), which stores 'stream' in _stream, which Dispose releases (Close()) only if _closable is true, set from !'leaveOpen', with leaveOpen: false
T:System.IO.MemoryStream tracked=false    # Dispose releases nothing
```

Ship the reviewed file in the library's package as `patina/MyLib.patina.txt` (or next to `MyLib.dll`), and Patina picks
it up in every project that references the library.

Limits: async methods (compiled into state machines), runtime intrinsics, and pool contracts can't be seen in IL;
abstract and interface members have no IL and are skipped (a virtual member's line describes its own implementation,
which an override may not share); releases in a catch block are cleanup after a failure and don't count; reference
assemblies have no IL, so point it at implementation assemblies. Against the .NET runtime's own assemblies it reproduces 61% of the hand-written BCL manifest's facts.

The command line is built on [CShell](https://github.com/tomlm/CShell)'s `Cli`.
