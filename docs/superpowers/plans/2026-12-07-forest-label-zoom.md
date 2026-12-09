# Modest forest label zoom improvement

Owner feedback: Android caption becomes visible only after excessive zoom. Absolute scale of the two user screenshots is unknown. Reproduce using the existing small fixture24 and a controlled resolution0.5971642835, plus a synthetic tapered forest through real MapView zoom controls.

Cause: the generic interior point can land in a locally narrow part. Existing complete-footprint checks hide the caption even when nearby parts of the same polygon have enough room. Keep those guards and the12px font/global5 scale limit/collision priorities.

Refinement evaluates eight source-fixed directions one original boundary-clearance away. Accept a point only with greater projected boundary distance and exact geographic space for the original maximum footprint. Movement is at most one original clearance; the distance-to-boundary Lipschitz bound caps projected clearance gain at2x. No far-away global anchor jump, data/type inference, route change or viewport-dependent repositioning.

- [x] Baseline regression and controlled phone/desktop before capture.
- [x] One source-class change; three known types at0.3/0.6/1.2, touch390/mouse1100 ZoomOut, nearby/stable anchor and rotated glyph containment.
- [x] Existing small SQLite regression, unknown/legacy/holes/coverage/switch tests preserved;44 targeted casesPASS.
- [x] Same-center/scale after captures: only the caption pixel region differs. Read-only independent review: no remainingP1/P2.
- [ ] Normal gates/hooks, same draft PR push, exact-head CI and artifact links. No merge/full-country jobs or new demo upload. Physical Android and live Windows GUI require separate platform evidence.
