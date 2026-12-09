# V1 search context interpretation

Goal: make complete street/address interpretations precede their exact-lane limits, preserving v1 packages and conservative fallback where roles cannot be proved.

Approved scope: one full street form, one actual house number when requested, a coherent locality witness and whole compatible parent components. Each query-token occurrence is consumed once. No format changes, cap increases, new parser framework, country build or unrelated UI changes.

- [x] Convert the generated192-case context matrix and numeric/ambiguous controls into deterministic acceptance; run against92386f0 and retain failures. Add focused role-conflict/token-multiplicity assertions where existing tests do not cover them.
- [x] Replace branch-specific context lists in `SqlitePlaceSearch.cs` with one exact interpretation matcher. Keep indexed own-name/typed seeds, ordinary reverse-token intersection and pre-LIMIT proof. Street/locality aliases require a single compatible mapped witness; missing/ambiguous v1 roles retain ordinary fallback.
- [x] Run generated acceptance and all reader/camera controls. Capture real EXPLAIN and measured comparable before/after query work/latency on hashed packages; distinguish SQLite work from admitted metadata/result caps.
- [x] Diagnose Linux UI failures and Windows timeout via authorized desktop reruns and focused evidence. Do not suppress failures, relax limits or change unrelated UI.
- [ ] Run existing lint/desktop/data/Android gates, review the bounded diff, update evidence/changelog, commit/push only a defensible result to the same draft and report exact CI status.

Review risks: alias+partial-parent composition; locality names shared across districts; literal numeric street vs explicit house; multiplicity/corpus/suffix; absent v1 role evidence. Tests must include crowded and uncrowded data because fallback conceals failed exact proof.
