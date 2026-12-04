# Private SQLite test seed batching

Base: reviewed #79 `a6072d6e9e7e43b3c2d53463195e53643eb3ec49`.
Only the existing test fixture and its 17 crowded 105-row loops change. They
expand to 28 existing theory/fact cases. All existing method statements, data,
case attributes and assertions restore byte-for-byte after removing the Seed
wrapper/receiver substitution. No loop contains a search, assertion, update,
external connection or other observer between inserts.

`SearchMap.Seed` owns one ordinary connection/transaction/command for that loop,
commits before returning, then disposes all three. `SeedWriter` and ordinary
single-place `Add` reuse the same insert SQL and parameter order. Target inserts,
updates and all reads remain outside the batch, in their original order.
Every case still owns a fresh private directory/database and reader; nothing is
cached or shared. DDL, constraints, index definitions, default transaction
isolation, non-pooling flag and cleanup are unchanged. Exceptions propagate;
a failed batch rolls back rather than exposing partial seed data. No existing
test observes such partial setup. No PRAGMA/durability relaxation is introduced.

The full class's seed loops require 2,940 -> 28 commits (target/update work
excluded). In the same nine fixed measurement cases as the prior diagnosis:

| Observed local total | Before | After |
| --- | ---: | ---: |
| Existing cases / inserted places / searches | 9 / 968 / 17 | 9 / 968 / 17 |
| Explicit commits | 968 | 32 |
| Fixture connection opens | 981 | 45 |
| Setup, milliseconds | 1158.191 | 162.678 |
| Commit time, milliseconds (setup subset) | 833.855 | 36.579 |
| Actual SearchAsync, milliseconds | 159.722 | 146.624 |

The single crowded-street case changes 106 -> 2 commits; the four numeric-street
cases each change 108 -> 4. Two address cases change 107 -> 3, two 108 -> 4.
[paired-results.json](paired-results.json) retains every case and canonical
schema/row/index traversal digest. All nine snapshots match, including alias
names, WKB, coordinates, typed keys and reverse/unique index contents. Both
variants also passed SQLite integrity checks and their unchanged assertions.

These are one paired Linux x64/.NET8.0.427 directional measurements with the
ordinary coverage collector/settings, fresh files and the same 180s process
budget. Query totals include cold/JIT effects; they are not a query-speed claim.
Windows root cause, timing and CI recovery remain unverified.

Instrumentation/canonical inspection ran after queries where applicable and was
removed before validating the shipping change. The scratch harness, complete
before/after TRX, phase records and instrumented sources remain under
`artifacts/seed-batching/` (not committed). No diagnostic workflow, timing flag,
production file, provider option, coverage setting or 180s gate is changed.
No push/hosted run or production merge is part of this change.
