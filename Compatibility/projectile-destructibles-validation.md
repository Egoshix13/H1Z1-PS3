# Projectile destructibles — target-client validation

Validated on 2026-09-06 with the pinned H1Z1 client build
`0.23.4.161178` (protocol 1087) against commit `31f6d79`.

The client completed `WaitForWorldReady` after consuming the new `0x92`
`AddSimpleNpc` stream. The first location streamed 137 shootable proxies in
batches of 20. Walking away exercised the wider retirement radius and removed
the old proxies without disconnecting or blocking the client.

The live weapon path then produced these measurements:

| Time | Weapon | Target | First accepted hit | Result |
|---|---|---|---:|---|
| 13:50:58 | Magnum | `Common_Props_TintedWindow01.adr` | 3,000 / 2,000 HP | destroyed, effect 165 |
| 13:51:49 | AK-47 | `Farm_Props_Fences_Post01.adr` | 2,000 / 5,000 HP left | destroyed by the second accepted hit, effect 5602 |
| 13:52:09 | AK-47 | `Farm_Props_Fences_Fence01.adr` | 2,000 / 5,000 HP left | destroyed by the second accepted hit, effect 5294 |
| 13:52:23 | AK-47 | `Farm_Props_Fences_Fence02.adr` | 2,000 / 5,000 HP left | destroyed by the second accepted hit, effect 5295 |

Every accepted shot arrived as `Weapon.ProjectileHitReport` naming the proxy's
`0xe0000000xxxxxxxx` character id. This proves the client performed the target
selection and occlusion test; the server did not infer a terrain hit from the
fire direction.

The generated Z2 index contains 65,362 destructible instances across 35 model
families. Of those, 65,288 have both a model id and a complete transform and can
use projectile proxies. The remaining 74 instances stay on the vehicle-collision
path until their two missing model ids are identified.
