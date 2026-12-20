# Electro and Crylink comparison with Xonotic

The stock Electro orb reaches its highest point a quarter of a second after a level shot.
The server already produced that arc. The client used a straight line between updates and
could draw the orb through the floor until the next update. The client now applies gravity
and checks the orb's four-unit half-size against the map.

## Electro flight and ammo

| Time after launch | Forward distance | Height above launch | Vertical speed |
| --- | ---: | ---: | ---: |
| 0.00 s | 0 | 0 | +200 |
| 0.25 s | 250 | 25 | 0 |
| 0.50 s | 500 | 0 | −200 |

Distances are in Quake units. The table assumes a stationary player, level aim and no collision.
[Xonotic's balance](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/bal-wep-xonotic.cfg#L241-263)
gives the orb 1,000 units per second forward and 200 along the player's view-up direction.
[Stock gravity](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/physicsX.cfg#L4)
is 800 units per second squared. A floor bounce returns 30% of the incoming normal speed.
The orb settles when the outgoing normal speed is below 40 units per second.

With unlimited ammo, six orbs used to turn zero cells into −12. The firing check allowed the
shots and the weapon still subtracted two cells for each one. Unlimited fire now leaves the
reserve unchanged. With finite ammo, [the combo check](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/weapons/weapon/electro.qc#L645-666)
reserves four cells for the bolt by default. Starting from eight cells, two orbs leave four.
Disabling the combo check allows four orbs and leaves zero.

## Visual effects

All 43 emitter blocks for the two weapons and their plasma trails matched the
[upstream effect file](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/effectinfo.txt)
in both `data/core.pk3dir/effectinfo.txt` and `data/core.pk3dir/vortex/original/effectinfo.txt`.
The comparison used the blocks in file order and ignored trailing whitespace. No art or
particle definitions changed.

| What to watch | Finding and correction |
| --- | --- |
| Electro orb in flight | The regular projectile incorrectly spun and shrank before expiry. Those animations belong to a separate timed combo effect. Reused projectiles also lost the blue light color defined by the trail. |
| Electro and Crylink muzzle flashes | Holding secondary fire could show only the first flash. Electro now follows the three-orb burst at 0.2-second intervals, then waits 1.2 seconds from the last orb. Crylink repeats eligible secondary volleys. |
| Impact particles | Both weapons now place particles two units clear of the impact surface. Damage still originates at the actual hit. |
| Crylink ricochet | The first surviving wall bounce lacked its impact particles and sound. The client now also receives the bouncing projectile type. |
| Crylink convergence | A full six-spike volley now produces one join sparkle alongside the leading spike's impact. The old code used the raw spike count for the sparkle and omitted the impact. |
| Crylink impact names | Primary resolves to `crylink_impactbig` and secondary to `crylink_impact`. Their five stock blocks are identical. Correcting the lookup matters when custom definitions differ. |

The relevant reference code is in [projectile drawing](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/client/weapons/projectile.qc),
[Electro](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/weapons/weapon/electro.qc)
and [Crylink](https://gitlab.com/xonotic/xonotic-data.pk3dir/-/blob/master/qcsrc/common/weapons/weapon/crylink.qc).

## Verification scope

`ElectroTests` exercises the firing code, including five seconds of held secondary fire
with Bromine's collision map loaded. `ProjectilePredictorTests` covers the client arc,
bounce, rest and server corrections. `ParticleDarkPlacesTests` compares simulated particles
with an independent implementation of the DarkPlaces rules using the same random numbers.
These checks do not measure the final image. Brightness, bloom and apparent trail density
still need a side-by-side look in the two games with the same camera and particle settings.
