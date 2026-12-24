# Apex Legends mount for s&box

An s&box mount that reads Apex Legends' asset files from your own Steam install and makes them usable in s&box: models,
materials, textures, sounds and maps show up in the asset browser under `mount://apex/`, the same way the built-in
mounts work.

It ships **no game assets**. Everything is read at runtime from your copy of Apex Legends, and nothing is converted to
files on disk. It contains no game code. This is a fan project, not affiliated with or endorsed by Electronic Arts or
Respawn Entertainment; Apex Legends and its assets belong to them.

**Don't redistribute Apex's assets.** The mount is for personal and experimental use with your own copy of the game.
Don't extract, re-upload or ship Apex models, textures, sounds, maps or other content, including in published s&box games.

## How this was made

This started as an exploration project, and it was written with heavy use of AI (Claude, by Anthropic). The person
publishing it directed the work, tested it in the editor and made the calls on what it should do; most of the code
itself was written by the AI. File formats were worked out from the game's asset files and from existing open-source
tools and documentation in the Apex/Titanfall modding community. Treat it accordingly: it works in the cases that
were tested, and there will be rough edges.

## Requirements

- Apex Legends installed through Steam (app 1172470). Without it, the mount shows as not installed and does nothing.
- s&box.
- Memory: the large maps are heavy. Loading one in the editor can take around 20 GB of RAM; small models and props are
  cheap.

## What it does

- **Models** from the shared paks, legend skins and charms: meshes, LODs, skins (material groups), skeletons and
  collision. Animations are decoded when a model is loaded. Collision is Apex's own: the simple shape players move
  against, so props like plants and cables aren't solid. Trace with `UseRenderMeshes` to hit the exact visible surface.
  A legend has some 4000 animations, and building them all takes about 7 GB of memory for a moment. A project can name
  the ones it wants in a text file `apex_animations.txt` in its assets folder, one model per line, `*` standing for
  anything: `pilot_light_wraith: wraith_run_*, wraith_idle_*`. Models it doesn't name keep all of theirs.
  Add the file to the project's packaged resource files too, or players who join won't have it.
  Hitboxes are Apex's own too, tagged `hitbox` and with their body part (`head`, `chest`, `left_leg` and so on).
  So are attachments (`muzzle_flash`, `L_HAND`, sight centres): use `Model.GetAttachment`, or a renderer's to follow the
  animation.
  What an animation does at certain moments (sounds, effects, footsteps, "ready to fire") is on the model as data:
  `Model.GetData<T[]>()` with a type of your own marked `[GameData( "sequence_data", AllowMultiple = true )]`, laid out as
  `Code/Loaders/ModelSequenceData.cs`. Nothing plays by itself; compare each event's `Cycle` with the animation's.
- **Materials and textures**: Respawn's specular/gloss materials drawn with the mount's own shader, adapted from
  Facepunch's Titanfall 2 shader: the textures are bound as they are (albedo, normal, gloss, specular, AO, cavity,
  emissive, opacity) and specular/gloss becomes metal/roughness per pixel. Blending, alpha testing, two-sided
  drawing and decal depth bias follow each material's own draw state. Textures are uploaded in their own block
  formats, with no CPU decoding.
- **Interface images** (`mount://apex/ui/<name>.vtex`): the 19,000 icons, badges, banners and loading screens of the menus and
  HUD, as textures with transparency. The game's paks leave out their names; the half that its settings and scripts mention
  have theirs back, such as `ui/rui/menu/...`, and the others are listed by ID as `mount://apex/ui/unnamed/<pak>/<id>.vtex`.
- **Maps** as scenes (`mount://apex/maps/<map>.scene`): world geometry split into cells, static props, and entities
  placed as models with their classname, keyvalues and tags (for example `door`) but no behaviour. Trigger volumes
  (lava, deadly pits, places without ziplines, ...) are trigger colliders with the same data and the tag `trigger`.
  The map's own sounds play while the game runs: humming lights, creaking metal and wind along an edge where they are
  (`MapSound`), and the background of each area (`MapSoundArea`). Only those near the listener are loaded. Both are
  ordinary components, with a volume, to change or remove.
  So do its effects: dust, steam, fire, butterflies (`MapEffect`), each while the camera is within the effect's own draw
  distance. Those that Apex's scripts start are placed too, but not enabled.
  A map with open water has its sea, waves and foam included. Each `water_body` is a `MapEntity` tagged "water" at the
  water's height, and each `water_wave_volume` a trigger; swimming is up to the game.
  The areas with a wind of their own are trigger colliders tagged `wind`, with their direction, speed and priority as
  `MapEntity` data (`Code/Loaders/MapLoader.Wind.cs` says what each value means). Nothing moves in the wind by itself.
  Doors, ziplines, damage and so on are game code, left to whoever uses the map. Map scenes keep s&box's generated navmesh but without its
  automatic jump and drop links: a battle royale map makes tens of thousands, which stall the editor. Turn the
  scene's navmesh GenerateLinks setting on to have them.
- **Color grading**: the game's grading tables as materials (`mount://apex/materials/correction/<name>.vmat`) for a
  Tonemapping component's curve material. Map scenes use their own, with the map's auto exposure settings.
- **Sounds** (`mount://apex/sounds/<group>/<name>.vsnd`): some 48,000 effects, ambiences and pieces of music, grouped by the
  first part of their name and decoded when they're loaded. The 268,000 voice lines aren't listed, as they would slow down
  mounting and bury the rest, but every sound there is loads by its name alone: `mount://apex/sounds/<name>.vsnd`, or
  `mount://apex/sounds/<language>/<name>.vsnd` for a voice in another installed language. Sounds with 4, 6 or 8 channels
  are mixed down to stereo.
- **Sound events** (`mount://apex/sounds/events/<name>.sound`): the 48,000 things the game plays by name, such as
  `weapon_vinson_loop_3p`, with its choice of sounds, loudness, random pitch, delays, distance falloff and loops. An event of
  several sounds at once is mixed, up to four times with other choices. To have its parts apart, add their number:
  `mount://apex/sounds/events/<name>/0.sound`. An event is there at once, and its sounds are added to it when they're
  decoded, so load it before it's needed. Events that are silent in the game have a volume of 0.
- **Surfaces** (`mount://apex/surfaces/<name>.surface`): what things are made of, from Apex's own collision data. A trace
  against a map or prop says so in its `Surface`: its name is Apex's ("snow", "metalgrate"), its tags are the names of the
  surfaces it's a kind of ("asphalt" is "rock" and "concrete"), and its base is the s&box surface most like it, for sounds and
  effects. They all have the friction of s&box's default surface.
- **Particle effects** as prefabs (`mount://apex/particles/<group>/<name>.prefab`), grouped by their name: muzzle flashes,
  impacts, explosions, trails. They're made of s&box's own particle components, plus a few of the mount's for what those can't do
  (where particles start, forces, ropes). The 8,400 effects that no other one uses are listed; the parts they're made of, and
  a map's own effects once the map is loaded, load by name alone: `mount://apex/particles/<name>.prefab`. Impacts point
  along their up axis, muzzle flashes and beams along forward. What the game moves or colors an effect with are its control
  points: objects in the prefab named `control point 1` and so on. A few take a color as their local position, red,
  green and blue from 0 to 255.
- **Patches**: paks are read as the game has them, with their newest patch applied.

## What it doesn't do (yet)

- **Sound is close, not exact.** Apex's sounds are compressed with RAD Audio, for which there was no open decoder. The one here
  (`Code/RadAudio/`) is our own. It was written from analysing the game's data files, with other recordings of the same
  sounds as a reference, and has no code from Epic, RAD Game Tools or the game. It accounts for every bit of practically
  all frames, but two things are approximate: how the energy of the upper frequencies is spread within a band (measured), and the
  noise that stands in for what the encoder left out (our own). Five sounds can't be decoded: three at 32 kHz, one with a
  setting that isn't known, and one without a header.
- **Map sounds leave out what isn't understood.** How the game picks between areas is worked out from the maps' own
  priorities. An area's kind of room is kept in its data but not used, as s&box works out echo from the walls itself.
- **Sound events are as they sound at rest.** What the game changes while it runs (how full the magazine is, how fast someone
  moves) is taken for a full magazine, standing still and so on. Filters over the distance, the steps that stop or limit
  other sounds, and one kind of setting that isn't understood are left out. A plain sound (`.vsnd`) loops if its name says so
  (`_lp`, `loop`).
- **Unlit effects** (glows, light shafts, holograms) aren't drawn on models and maps.
- **Particle effects are close, not exact.** About half of the 30,700 particle systems that draw something are converted with
  everything they do, a quarter with something left out or simplified, and a fifth aren't drawn: those whose particles are
  meshes with an unlit effect material, and heat haze and shock waves, which bend what's behind them. Also missing: decals, colors that
  move along a ramp, a second texture over the first, and pulsing that goes on for as long as the effect does. Noise is
  random instead, and what depends on the distance to the player is as it is at 500 units.
- **Faded world overlays**: decals and blend layers that fade by vertex alpha (drips, worn ground patches, bolt
  decals) are drawn faded by it, as blended surfaces; the vertex colour's RGB isn't used. Glass, signs and painted
  decals are drawn as they are.
- **Terrain**: the roads and tracks painted over it aren't drawn, and its textures repeat more visibly than in the game.
- **Water** reflects the sky rather than its surroundings, and only open water (a sea) refracts. The small ripples of a
  sea are the game's own simulation, so a normal map stands in for them. From below, a sea isn't drawn, as in the game.
- Some lighting differs from the game: there's no light through leaves, for one.

## Installing for development

Run `install.ps1` to link this folder into s&box's `mounts` folder (`-SboxDir` if s&box isn't in the default Steam
location), then restart s&box. `uninstall.ps1` removes the link.

## Licence

GPL-3.0-or-later; see [LICENSE](LICENSE). The Oodle decompressor in `Code/Oodle/` is ported from
[ooz](https://github.com/powzix/ooz) by Powzix (GPL-3.0-or-later), which is why the whole mount is under the GPL. See
[THIRD_PARTY_NOTICES.md](THIRD_PARTY_NOTICES.md). The same notices are in `ThirdPartyNotices.txt`, the file s&box
shows for a mount (right-click the mount in the menu's mount list, then "Third-party notices").
