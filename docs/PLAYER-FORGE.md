# Player Forge

Open **Profile → Player Forge** from the Vortex Arena menu. Choose a starting character, or reopen the Forge character you are wearing. The characters are cosmetic. They use the same player collision hull and rules as everyone else.

## Build a character

- **Roster** has three groups:
  - *Outfits*: Meridian, Solstice, Relay, Ranger, Pathfinder, Wisp, Zenith, Vesper, Regent and Cipher wear armor from head to foot; Drifter and Nomad wear a field jacket, cargo trousers and boots. Solstice, Pathfinder, Regent and Nomad are the outfits of Meridian, Ranger, Vesper and Drifter made for the other body, in colors of their own.
  - *Without a helmet*: people with a face and hair of their own: Trooper, Veteran, Raider, Scout, Pilot, Engineer, Commander, Gunner and Smuggler.
  - *Specialists*: outfits put together from several kits with gear on top: Bulwark, Specter, Lynx, Seraph, Harrier, Medic, Mechanic, Marshal and Outrider. They show what mixing pieces can do.
- **Body** chooses the frame and the movement style. Armored characters have a male and a female frame, and sliders for width, bulk, waist, thighs and helmet size. Quick, Heavy and Loose change the playback cadence and the head and torso motion in idle, crouched idle and taunt. **Stance** is how the character stands in front of you in the forge: ready, planted, coiled, easy, proud or exact. It has no effect in a match.
- **Armor** picks each piece on its own: helmet, chest, shoulders, arms, gauntlets, waist, thighs, knees, shins and boots, over any undersuit. Pieces of different outfits fit together. The helmet list also holds the bare heads made for the chosen frame. **Wear** runs from factory new to battered; **Seed** moves the scratches.
- **Equipment** and **Fantasy** go on top of any outfit: visors, a respirator, belt kits, a radio pack, reactor, jets or scabbard on the back, animal ears and receivers, three pairs of wings and three tails. A tail and a belt kit share the small of the back, so choosing one takes off the other.
- **Everyday clothes, feminine** and **Everyday clothes, masculine** (on the Outfit and Face & hair pages) switch to a person with adjustable skin, face and body sliders and a wardrobe of tops, bottoms, shoes, hats and hair. The plainer and cruder pieces stand at the end of each list, and Random leaves them out. Body and face sliders deform the fitted clothing that carries the matching morph. Choosing a separate top or bottom replaces a full set. The gear above fits this body too.
- **Face & hair** zooms to the head of such a person. Characters with a sculpted head keep their own face; their skin, hair and iris colors are on the Paint page, and face paint is under **Markings**.
- **Team** chooses which parts show the player's colors, and the emblem: which one, and whether it is painted on the chest, a shoulder, an arm or all of them.
- **Paint** starts with twelve color schemes that recolor the whole outfit at once. Below them are a color picker, swatches and a reset per layer: coat, trim, accent, metal, undersuit, webbing, visor and lights, and also skin, hair and iris for a character without a helmet. Apply one of nine patterns, from herringbone to racing stripe, and choose a matte, satin, lacquer or brushed metal finish.
- **Worn** hides a layer without forgetting its selection. Enable **Team** on a layer to include it in the player's color masks. The five swatches under the preview simulate neutral, red, blue, yellow and pink.
- **Surprise me** starts from one of the characters, swaps whole groups of pieces for those of another outfit and picks a color scheme. **Random** changes the open section. Choose a style, restrict changes to worn pieces, or lock individual selections. **Start over** returns to Meridian.

## Inspect and share

Drag to turn, right-drag to pan and scroll to zoom. Double-click to return to the front. Without a weapon the character takes its stance with empty hands. Choosing a weapon switches to the two-handed hold. The action menu previews the rig's clips. Pause or drag the time slider to check an individual frame.

| Key | Action |
| --- | --- |
| 1 / 2 / 3 | Front, side, back |
| 0 / T | Fit, toggle spin |
| Space / R | Play or pause, random character |
| N / D | Toggle numbers, open model details |
| Ctrl+Z / Ctrl+Y / Ctrl+Shift+Z | Undo or redo |
| Ctrl+O / Ctrl+S | Import, export player pack |

**Copy code** copies the character as text that starts with `VF2-`. **Paste** reads it in another copy of Vortex Arena with the same Player Forge data. **Import** also reads a saved `.forge` file. Codes from earlier test versions (`VF1-`) are not accepted.

**Picture** saves a transparent PNG. **Export GLB** saves the editable character and its material textures for a 3D editor. These files go in the user's game folder, normally `~/XonData`. The status bar shows the actual path.

**Export PK3** creates and mounts a new player package in the user's `data` folder. **Wear** also selects it in the profile. **Test match** creates a pack and starts a five-minute third-person deathmatch with one bot. This needs an installed deathmatch map with bot waypoints. The test uses that model and camera for the match only. Each export has its own filename, so it never overwrites an older design.

For multiplayer, install the same PK3 on the server and the other clients before starting. The native server checks the requested pack ID and its model sidecars. Only the model name travels with the player. Clients without a matching pack fall back to Erebus. The server's forced-character rule takes precedence. A local third-person preview can still show the player's own installed character when the server has no copy.

Each package holds the character at three levels of detail. In a match the game draws the simpler ones for players further away: closer in on a small screen, further out when you zoom. The Ultra and Ultimate effects presets always draw the full one; `cl_playerdetailreduction 0` does the same. Stock characters follow the same rule with the `_lod1` and `_lod2` models that Xonotic ships beside them; only Mega Erebus always stays in full, because its simpler versions have other colours.

## Hats and capes

A hat and a cape go on over any character, stock or made in the Forge. Choose them on the **Hat** and **Cape** parts of the Profile page, or on the **Hat & cape** page of the Forge. Pointing at one tries it on. They belong to the player and not to the character, so they stay when you change models, and they are not part of a character code or pack.

- **Hats:** Santa hat, crown, top hat, wizard hat, Viking helmet, cowboy hat, beanie, baseball cap, samurai kabuto, halo, pirate tricorn, beret, headphones, jester hat, traffic cone, chef hat, party hat, fez, sombrero, propeller cap, hard hat, devil horns, graduation cap and straw hat.
- **Capes:** classic cloak, battle cape, royal mantle, twin-tail scarf, cyber cape and hooded cloak. The cloth has weight: it trails when you run, falls when you stop and stays off your back and legs.

The game makes these shapes itself and cuts each one to the head or back of the model, so nobody has to install anything to see them. Some parts take the player's glow color. In first person you do not see your own, only their shadow.

| Setting | Meaning |
| --- | --- |
| `_cl_player_hat` | Your hat: `none` or a name such as `santa` or `tophat` |
| `_cl_player_cape` | Your cape: `none`, `classic`, `battle`, `mantle`, `twintail`, `cyber` or `hooded` |
| `cl_player_cosmetics` | `0` hides everybody's hats and capes on your screen (also under Settings, **Hats and capes**) |

A choice reaches the server as the command `player_cosmetics <hat> <cape>`, and the other players see it at once. Stock Xonotic servers do not know the command, so nobody sees hats or capes there.

The Forge's own **Hat** in the everyday wardrobe is different: it is part of the character's mesh. Hair under it is pressed flat so it cannot stand out through the hat. A character with such a hat keeps it, and a hat chosen here is not drawn on top. Packs exported before this rule existed do not say that they have a hat, so export those again to avoid wearing two.

## Bring a model

Import GLB, glTF, VRM or OBJ. Embed the textures or put local buffers, images and the OBJ material file beside the model. The importer accepts up to 64 MiB in total, 32 surfaces and 250,000 vertices.

For skinned meshes the importer reads the VRM humanoid bone list or recognizes common joint names, including Mixamo and Erebus. It aligns the limbs with the arena skeleton, folds helper weights into their nearest recognized parent and keeps the four strongest influences per vertex. **Details** shows how many surfaces transferred. Other surfaces are fitted by shape. For this fallback, use a standing humanoid facing +Z with Y up and arms extended in a T or A pose.

Base colors and diffuse textures carry over. Original animation clips, custom shaders and expressions do not transfer. Imported characters share through a PK3 or GLB, because a recipe refers only to installed catalog pieces.

Check the pose before exporting. Large garments, extreme slider combinations and nonstandard anatomy can intersect. Preview lighting differs from map lighting. Alternate clients may render alpha-cutout hair and masks differently.

For the asset compiler and test commands see [the generator notes](../tools/playerforge/README.md).
