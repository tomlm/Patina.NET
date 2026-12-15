# Coverage: Rust footguns

Which of the memory and ownership mistakes Rust's compiler prevents Patina catches.

The Patina column assumes [strict mode](../README.md#strict-mode) (`<PatinaStrict>true</PatinaStrict>`), where every
Warning rule is an Error. A ✅ means the error stops the build until the code is correct, even when you write the fix
yourself.

✅ the build forces the fix · ⚠️ partly · ⏳ designed, not built · ❌ not caught

| # | Rust footgun | Patina (strict) |
| --- | --- | --- |
| 1 | Use after free (released lease or pooled object) | ✅ [PAT002](rules/PAT002.md) / [PAT003](rules/PAT003.md) |
| 2 | Use after move | ✅ [PAT002](rules/PAT002.md) / [PAT003](rules/PAT003.md) |
| 3 | Double free | ✅ [PAT004](rules/PAT004.md), [PAT011](rules/PAT011.md) |
| 4 | Leak (forgot to free) | ✅ [PAT001](rules/PAT001.md) / [PAT006](rules/PAT006.md) / [PAT008](rules/PAT008.md); strict also tracks every `IDisposable` |
| 5 | Drop after a conditional move | ✅ [PAT001](rules/PAT001.md) / [PAT003](rules/PAT003.md); a value keeps its `using` and is given away with [`Own.Give(x)`](Annotations.md#giving-a-value-away-owngive), which empties the variable |
| 6 | Implicit copy, two owners | ✅ [PAT010](rules/PAT010.md) ¹ |
| 7 | Owned value in a copying generic | ✅ [PAT026](rules/PAT026.md) |
| 8 | Owned value escapes to unowned storage | ✅ [PAT005](rules/PAT005.md) |
| 9 | Dangling borrow (view or lambda outlives owner) | ✅ [PAT021](rules/PAT021.md) |
| 10 | Allocation outlives its allocator | ✅ [PAT025](rules/PAT025.md) |
| 11 | Arena object escapes its region | ✅ [PAT032](rules/PAT032.md) |
| 12 | Use after arena reset | ✅ [PAT035](rules/PAT035.md), [PAT002](rules/PAT002.md); Debug builds also check every access through a [`[NativeObject]`](NativeObjects.md) handle |
| 13 | Borrow held across `await` | ⚠️ [PAT033](rules/PAT033.md), arena objects only |
| 14 | Releasing a value you only borrowed | ✅ [PAT007](rules/PAT007.md) |
| 15 | Moving out of something an owner still holds | ✅ [PAT023](rules/PAT023.md), [PAT018](rules/PAT018.md) |
| 16 | Move inside a loop | ✅ [PAT012](rules/PAT012.md) |
| 17 | Using a receiver after a consuming call | ✅ [PAT002](rules/PAT002.md) / [PAT003](rules/PAT003.md); [PAT028](rules/PAT028.md) for a borrowed receiver |
| 18 | Iterator invalidation / span after the buffer grows | ⚠️ only after `[InvalidatesBorrows]` |
| 19 | Mutation while borrowed | ❌ |
| 20 | Two `&mut` to the same data | ❌ |
| 21 | Data races | ❌ |
| 22 | `unsafe`, reflection, `Unsafe.As` | ❌ out of scope |

¹ [PAT024](rules/PAT024.md) (an owned struct with mutating members copied into a borrowing parameter) is an Info rule,
and strict mode leaves Info rules alone. That narrower case stays advisory unless you raise it in `.editorconfig`.

## Not caught yet

Rows 18-21 (aliasing XOR mutability, and data races) are the checks Patina doesn't make yet; row 18 is caught only after an
`[InvalidatesBorrows]` call.
