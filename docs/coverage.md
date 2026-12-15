# Coverage: Rust footguns

Which of the memory and ownership mistakes Rust's compiler prevents Patina catches, compared with
[Keen#](https://github.com/tomlm/ScopeSharp), the C# dialect that lowers to C# checked by Patina.

The Patina column assumes [strict mode](../README.md#strict-mode) (`<PatinaStrict>true</PatinaStrict>`), where every
Warning rule is an Error. A ✅ means the error stops the build until the code is correct, even when you write the fix
yourself.

✅ the build forces the fix · ⚠️ partly · ⏳ designed, not built · ❌ not caught

| # | Rust footgun | Patina (strict) | Keen# |
| --- | --- | --- | --- |
| 1 | Use after free (released lease or pooled object) | ✅ [PAT002](rules/PAT002.md) / [PAT003](rules/PAT003.md) | ✅ |
| 2 | Use after move | ✅ [PAT002](rules/PAT002.md) / [PAT003](rules/PAT003.md) | ✅ |
| 3 | Double free | ✅ [PAT004](rules/PAT004.md), [PAT011](rules/PAT011.md) | ✅ |
| 4 | Leak (forgot to free) | ✅ [PAT001](rules/PAT001.md) / [PAT006](rules/PAT006.md) / [PAT008](rules/PAT008.md); strict also tracks every `IDisposable` | ✅ automatic |
| 5 | Drop after a conditional move | ✅ [PAT001](rules/PAT001.md) / [PAT003](rules/PAT003.md); an owned struct keeps its `using` and moves out with `x.Move()` ([`[return: Moved]`](Annotations.md#moving-out-of-a-using-variable)), a class needs `finally` + `Own.Take` | ✅ automatic drop flags |
| 6 | Implicit copy, two owners | ✅ [PAT010](rules/PAT010.md) ¹ | ✅ |
| 7 | Owned value in a copying generic | ✅ [PAT026](rules/PAT026.md) | ✅ |
| 8 | Owned value escapes to unowned storage | ✅ [PAT005](rules/PAT005.md) | ✅ |
| 9 | Dangling borrow (view or lambda outlives owner) | ✅ [PAT021](rules/PAT021.md) | ✅ |
| 10 | Allocation outlives its allocator | ✅ [PAT025](rules/PAT025.md) | ✅ |
| 11 | Arena object escapes its region | ✅ [PAT032](rules/PAT032.md) | ✅ |
| 12 | Use after arena reset | ✅ [PAT035](rules/PAT035.md), [PAT002](rules/PAT002.md); Debug builds also check every access through a [`[NativeObject]`](NativeObjects.md) handle | ✅ |
| 13 | Borrow held across `await` | ⚠️ [PAT033](rules/PAT033.md), arena objects only | ⚠️ same |
| 14 | Releasing a value you only borrowed | ✅ [PAT007](rules/PAT007.md) | ✅ |
| 15 | Moving out of something an owner still holds | ✅ [PAT023](rules/PAT023.md), [PAT018](rules/PAT018.md) | ✅ |
| 16 | Move inside a loop | ✅ [PAT012](rules/PAT012.md) | ✅ |
| 17 | Using a receiver after a consuming call | ✅ [PAT027](rules/PAT027.md)–[PAT031](rules/PAT031.md) | ✅ |
| 18 | Iterator invalidation / span after the buffer grows | ⚠️ only after `[InvalidatesBorrows]` | ⏳ |
| 19 | Mutation while borrowed | ❌ | ⏳ |
| 20 | Two `&mut` to the same data | ❌ | ⏳ |
| 21 | Data races | ❌ | ❌ non-goal for v1 |
| 22 | `unsafe`, reflection, `Unsafe.As` | ❌ out of scope | ❌ out of scope |

¹ [PAT024](rules/PAT024.md) (an owned struct like `PooledList<T>` copied into a borrowing parameter) is an Info rule,
and strict mode leaves Info rules alone. That narrower case stays advisory unless you raise it in `.editorconfig`.

## Patina and Keen#

In strict mode, Patina and Keen# catch the same mistakes on rows 1-17. The difference there is how much code you
write: Patina makes you write the `using`, the `finally` and the `Own.Take`, and Keen# writes them for you. Rows 18-20
(aliasing XOR mutability) are the only checks Keen# would add, and they aren't built yet.
