# Patina rules

All rules are in category `Ownership` and configurable through `.editorconfig`
(`dotnet_diagnostic.PAT010.severity = suggestion`). Each page has examples, why it matters, and how to fix it; the
diagnostic links to its page. Code fixes support Fix All (document, project, solution) and add `using Patina;` when
they need it.

Set `<PatinaStrict>true</PatinaStrict>` in a project to raise every Warning rule below to Error (and track every
`IDisposable`); Error and Info rules keep their defaults, and `.editorconfig` still overrides any rule. See
[Strict mode](../../README.md#strict-mode).

PAT020, PAT022 and PAT041 were never released: the first two were reserved in the original design, and PAT041 was
removed during 3.0.0 development. Their IDs aren't reused.

| Rule | Default | Fires when | Code fixes |
| --- | --- | --- | --- |
| [PAT001](PAT001.md): Owned value may leak | Warning | An owned value is still Live on some path to exit, or is overwritten while Live | Declare with `using` (when the value is never given away, or only with `Own.Give`) · Release in a `finally` block, turning hand-offs into `Own.Give(x)` · Mark a deliberate leak with `Own.Forget` |
| [PAT002](PAT002.md): Use after give or release | Error | A value is used after it was given away or released, on every path; or a view (span, memory, pointer) after its owner was released, given away, or reset by an `[InvalidatesBorrows]` method |  |
| [PAT003](PAT003.md): Possible use after give or release | Warning | A value is used after it was given away or released, on some path |  |
| [PAT004](PAT004.md): Double release | Error | A value is released again after a release on some path | Remove the second release (only when the first is unconditional) |
| [PAT005](PAT005.md): Owned value escapes to unowned storage | Warning | An owned value escapes to storage that doesn't own it: a non-`[Owns]` field of an ownership-aware type, a static, a collection that is not `[Owns]`, a box, or a lambda that keeps it | Mark the destination field `[Owns]` (or the collection it was added to) · Hand off with `Own.Escape` |
| [PAT006](PAT006.md): Owned field not released | Warning | An `[Owns]` member isn't released on every path of `Dispose`/`DisposeAsync`, or the type has no `Dispose` | Release the member in `Dispose` · Declare `: IDisposable` (Patina generates `Dispose`) · Implement `Dispose` |
| [PAT007](PAT007.md): Borrowed value released | Warning | A method releases a value it only borrowed | Mark the parameter or field `[Owns]` |
| [PAT008](PAT008.md): Ownership discarded | Warning | An owned result is discarded, used once as a temporary, or passed to a parameter that only borrows it | Keep the value in `using var <name>` |
| [PAT009](PAT009.md): Giving away a using variable | Error | A `using` local is handed off out of its scope (returned, stored, or passed to a new owner that outlives it) without `Own.Give`, which would empty it | Wrap in `Own.Give(x)`; release in a `finally` block instead of `using`, giving hand-offs with `Own.Give(x)` |
| [PAT010](PAT010.md): Implicit copy of owned value | Warning | An owned local is aliased (`var b = a;`) without `Own.Give` | Write `Own.Give(a)` |
| [PAT011](PAT011.md): Rental returned to a different pool | Error | A rental is returned to a different pool than it came from (`ArrayPool`, or a custom pool using `[Releases]`) | Return the rental to the pool it was rented from |
| [PAT012](PAT012.md): Owned value given away inside a loop | Error | A value is given away inside a loop but assigned outside it |  |
| [PAT013](PAT013.md): Async-disposable owned field released synchronously | Info | Generated `Dispose` releases an async-disposable field synchronously | Declare `partial ValueTask DisposeAsync()`, or list `IAsyncDisposable` next to a declared `IDisposable` |
| [PAT014](PAT014.md): Generated Dispose cannot be produced | Error | Generated disposal was requested (`: IDisposable` with no `Dispose`, a partial `Dispose`, or `[Owns]` on a type with a disposable base) but can't be produced (not partial, nothing to release, no base `Dispose(bool)` to chain to) | Make the type (and its containing types) partial |
| [PAT015](PAT015.md): Invalid release member | Error | `[Owns(Pool = …)]` or `[Owns(Release = …)]` names a missing or wrongly shaped member |  |
| [PAT016](PAT016.md): Owned field has no known release method | Warning | An `[Owns]` field's type has no known release method |  |
| [PAT017](PAT017.md): Forgotten value released | Warning | A value marked with `Own.Forget` is released | Remove the release of a value forgotten on every path |
| [PAT018](PAT018.md): Ownership claimed from an owner | Warning | `Own.Claim` of something owned elsewhere: a declared borrow, a borrowed parameter, or a field | `Own.Take(ref _field)` for an `[Owns]` field · Mark the parameter `[Owns]` and write `Own.Give(p)` |
| [PAT019](PAT019.md): Unverified ownership assertion | Info | Inventory of unverified assertions (`Own.Claim`, `Own.Give` into an unannotated parameter); raise it to review or forbid them |  |
| [PAT021](PAT021.md): Borrow outlives its owner | Warning | A value is released while something borrowing it has escaped: a view into a buffer (`Span`, `Memory`, `ArraySegment`, pointer), or a lambda that captured it (returned, stored, or run later) |  |
| [PAT023](PAT023.md): Value held by an owner released or given away | Warning | A value stored in an `[Owns]` member or collection of this object is released, or handed to another owner, while the object still holds it |  |
| [PAT024](PAT024.md): Owned struct copied into a borrowing parameter | Info | An owned struct with mutating members (such as a list that grows into a new array) is passed by value to a parameter that only borrows it; a copy that grows returns storage the caller still uses |  |
| [PAT025](PAT025.md): Allocation outlives its allocator | Warning | An allocator this method owns (a pool) is released while a value allocated from it with an `[AllocatedFrom]` method is still live, or after that value escaped (returned, stored, handed to an owner) |  |
| [PAT026](PAT026.md): Owned type passed to a copying generic | Warning | An `[Owned]` (non-copyable) type is used as a type argument for a type parameter that is not `[NoCopy]` (`new List<RentedArray<int>>()`, `Enumerable.Repeat(array, 3)`) |  |
| [PAT027](PAT027.md): Invalid [Consuming] method | Error | `[Consuming]` on a static method, or on a method of a type Patina doesn't track |  |
| [PAT028](PAT028.md): [Consuming] called on a borrowed receiver | Warning | A `[Consuming]` method is called on a receiver this code only borrows: a parameter that isn't `[Owns]`, an `in`/`ref` parameter, a field not taken out first, `this` in a method that borrows it, or a `[return: This]` result on a variable | Start the chain from `Own.Give(b)`, or mark the parameter `[Owns]` |
| [PAT029](PAT029.md): [return: This] method does not return its receiver | Error | A `[return: This]` method returns something other than `this`, returns void, is static, or has a return type that isn't its containing type or a base of it |  |
| [PAT030](PAT030.md): Override does not satisfy [return: This] | Error | An override or interface implementation of a `[return: This]` method returns something other than `this` |  |
| [PAT031](PAT031.md): [Consuming] and [return: This] on the same method | Error | A method is marked both `[Consuming]` and `[return: This]` | Remove `[Consuming]` |
| [PAT032](PAT032.md): Arena object escapes its region | Error | An `[ArenaObject]` value goes somewhere that may outlive its arena's region: a static, a heap object, an object from an outer region, a return past its region, a parameter that may keep it, or a lambda that may run later (`Task.Run`, a thread, an event) | Mark the parameter `[Borrowed]` |
| [PAT033](PAT033.md): Borrowed arena object used after await | Error | An async method uses an `[ArenaObject]` value from its caller's region after an `await`, when the caller may have reset its arena |  |
| [PAT034](PAT034.md): Invalid region annotation | Error | `[return: RegionOf]` or `[StoredIn]` names the receiver of a static method, or a parameter the method doesn't have |  |
| [PAT035](PAT035.md): Arena object used after its arena was reset | Error | An `[ArenaObject]` value allocated from an arena before its `Reset()` (or its release) is used after it, later in the method or in a later loop iteration |  |
| [PAT036](PAT036.md): Invalid [Recyclable] type | Error | `[Recyclable]`, or `[ArenaObject]` on a class, on a type the generator can't take: not `partial` (or a containing type isn't), abstract, static, a struct or `ref struct`, private or file-local, or generic on .NET 8 | Make the type (and its containing types) partial |
| [PAT037](PAT037.md): [Recyclable] base class has instance fields | Error | A `[Recyclable]` class derives from a class with instance fields that isn't `[Recyclable]` or an `[ArenaObject]` class, whose fields a recycled object would keep |  |
| [PAT038](PAT038.md): [Recyclable] type has no accessible constructor | Error | A `[Recyclable]` class has no public or internal constructor for the generated factories to run |  |
| [PAT039](PAT039.md): NewObject on a [Recyclable] type skips its constructor | Warning | `arena.NewObject<T>()` or `pool.NewObject()` for a `[Recyclable]` class, which hands out the object as its last user left it | Use `arena.New<T>()` / `pool.New()` (when the class has a parameterless constructor) |
| [PAT040](PAT040.md): Recycled object factory called for a different class | Error | `arena.New<Derived>(...)` resolves to a `[Recyclable]` base class's factory, because `Derived` has no constructor taking those arguments |  |
| [PAT041](PAT041.md): Invalid [return: Given] method | Removed | Removed before 3.0.0 shipped, with `[return: Given]`: `Own.Give(x)` clears any variable, `using` ones included |  |
| [PAT042](PAT042.md): Ownership of a public member isn't declared | Info | A public member's body implies `[Owns]`, `[Borrowed]`, `[StoredIn]`, `[return: Owned]`, `[return: RegionOf]` or `[return: This]`, which its signature lacks (Patina infers them for members only this compilation calls) | Add inferred ownership attributes (Fix All) |
| [PAT043](PAT043.md): Invalid [NativeObject] type | Error | `[NativeObject]` on a type the generator can't take: not a partial struct, nested, generic, a ref struct, unsafe code not allowed, or the handle's name taken | Make the struct partial |
| [PAT044](PAT044.md): [NativeObject] struct has a managed field | Error | A `[NativeObject]` struct has a field the GC has to see (a class, string, array...) |  |
| [PAT045](PAT045.md): Native object held by value | Info | A field holds another native object by value where its handle (`<Name>Ref`) was probably meant |  |
| [PAT046](PAT046.md): Native object allocated from a managed arena | Error | A `[NativeObject]` struct allocated from a managed `Arena`, whose memory can move |  |
| [PAT047](PAT047.md): Owned member on an arena-only type | Warning | An `[Owns]` member of an `[ArenaObject]`, or of a `[Recyclable]` type that isn't `IDisposable`: the arena never disposes it |  |
| [PAT048](PAT048.md): Own.Give clears a readonly field | Info | `Own.Give(_field)` on a `readonly` field, which it resets to `default` |  |
| [PAT049](PAT049.md): Arena object class used with an ObjectPool | Warning | `ObjectPool<T>` of an `[ArenaObject]` class: pooled objects aren't arena-bound, so the region checks don't fit them; use separate types |  |
| [PAT050](PAT050.md): Redundant [Recyclable] on an arena object class | Info | `[Recyclable]` beside `[ArenaObject]` on a class, which already implies it | Remove `[Recyclable]` |
| [PAT051](PAT051.md): Allocation in [NoGC] code | Error | `[NoGC]` code allocates on the GC heap (`new` of a class, arrays, boxing, strings built at run time, capturing lambdas, ...) or calls a member that does |  |
| [PAT052](PAT052.md): Call from [NoGC] code to a member not known to be allocation-free | Warning | A virtual or interface member without `[NoGC]`, a delegate, or a library member without `[NoGC]` or a manifest entry | Add to the project manifest |
| [PAT053](PAT053.md): [NoGC] on code that always allocates | Error | `[NoGC]` on an async method or an iterator | Mark it `[NoGC(false)]` |
| [PAT054](PAT054.md): Override or implementation of a [NoGC] member allocates | Error | An override or implementation of a `[NoGC]` member allocates |  |
| [PAT055](PAT055.md): Ownership attribute on a parameter it can't apply to | Error | `[Owned]` on a parameter that isn't `out`, or `[OwnsWhen]` on an `out` parameter |  |
| [PAT056](PAT056.md): Memory or Segment of an array that owns its elements | Error | `RentedArray<T>.Memory` or `.Segment` where `T` is disposable, which always throws | |
| [PAT900](PAT900.md): Invalid ownership manifest entry | Warning | A line in a `*.patina.txt` manifest can't be parsed |  |
