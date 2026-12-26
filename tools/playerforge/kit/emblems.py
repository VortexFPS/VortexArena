"""Where each outfit takes the painted emblem a player may choose (Chest, Shoulders, Arms).

A point near the plate, the way the plate faces there, and half the width of the emblem, in the A pose the kits are
made in and on the character's left. pack.py moves the point onto the plate and writes it to kits.json. Left out: the
plate has no room for one. The game paints on `coat` and `accent` paint only, so bolts, grooves and lettering stay.
"""

SHOULDER = ((10.8, 1.4, 26.8), (0.84, 0.0, 0.54), 1.2)
ARM = ((18.8, 0.3, 13.6), (0.74, 0.0, 0.6), 1.15)


def chest(z, size=1.6, x=0.0):
    return (x, -5.5, z), (0, -1, 0), size


EMBLEMS = {
    "meridian": {"Chest": chest(24.6, 1.35), "Shoulders": ((10.6, 1.4, 27.3), (0.84, 0.0, 0.54), 1.05), "Arms": ARM},
    "relay": {"Chest": chest(24.6, 1.35, -2.4), "Shoulders": SHOULDER, "Arms": ((20.6, 0.0, 12.0), (0.74, 0.0, 0.6), 1.05)},
    "ranger": {"Chest": chest(24.3, 0.95, -2.7), "Shoulders": ((10.9, 0.3, 26.0), (0.84, 0.0, 0.54), 0.95), "Arms": ARM},
    "wisp": {"Chest": chest(24.7, 1.15, 1.35), "Shoulders": ((10.8, 1.4, 27.2), (0.8, 0.0, 0.6), 1.05), "Arms": ((18.0, 0.4, 14.6), (0.74, 0.0, 0.6), 1.05)},
    "zenith": {"Chest": chest(24.6, 1.15, -3.1), "Shoulders": SHOULDER, "Arms": ARM},
    "vesper": {"Chest": chest(24.0, 1.3, -3.0), "Shoulders": SHOULDER, "Arms": ARM},
    "cipher": {"Chest": chest(24.0, 1.3), "Shoulders": ((12.2, 1.3, 20.6), (0.62, 0.0, 0.78), 1.1), "Arms": ARM},
    "drifter": {"Chest": chest(24.0, 1.3, -3.0), "Shoulders": SHOULDER, "Arms": ARM},
}
