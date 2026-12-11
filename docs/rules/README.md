# Patina rules

| ID | Title | Severity | Code fix |
| --- | --- | --- | --- |
| [PAT001](PAT001.md) | Owned value may leak | Warning | Yes |
| [PAT002](PAT002.md) | Use after move or release | Error |  |
| [PAT003](PAT003.md) | Possible use after move or release | Warning |  |
| [PAT004](PAT004.md) | Double release | Error | Yes |
| [PAT005](PAT005.md) | Owned value escapes to unowned storage | Warning | Yes |
| [PAT006](PAT006.md) | Owned field not released | Warning | Yes |
| [PAT007](PAT007.md) | Borrowed value released | Warning | Yes |
| [PAT008](PAT008.md) | Ownership discarded | Warning | Yes |
| [PAT009](PAT009.md) | Move out of a using variable | Error | Yes |
| [PAT010](PAT010.md) | Implicit copy of owned value | Warning | Yes |
| [PAT011](PAT011.md) | Rental returned to a different pool | Error | Yes |
| [PAT012](PAT012.md) | Owned value moved inside a loop | Error |  |
| [PAT013](PAT013.md) | Async-disposable owned field released synchronously | Info | Yes |
| [PAT014](PAT014.md) | Generated Dispose cannot be produced | Error | Yes |
| [PAT015](PAT015.md) | Invalid release member | Error |  |
| [PAT016](PAT016.md) | Owned field has no known release method | Warning |  |
| [PAT017](PAT017.md) | Forgotten value released | Warning | Yes |
| [PAT018](PAT018.md) | Ownership claimed from an owner | Warning | Yes |
| [PAT019](PAT019.md) | Unverified ownership assertion | Info |  |
| [PAT021](PAT021.md) | Borrow outlives its owner | Warning |  |
| [PAT023](PAT023.md) | Value held by an owner released or moved | Warning |  |
| [PAT024](PAT024.md) | Owned struct copied into a borrowing parameter | Info |  |
| [PAT900](PAT900.md) | Invalid ownership manifest entry | Warning |  |
