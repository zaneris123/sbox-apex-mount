# Third-party notices

`ThirdPartyNotices.txt` has the same notices as plain text: s&box reads that file from a mount's root folder
(`Sandbox.Mounting.Directory.GetThirdPartyNotices`) and shows it from the mount's menu, and its mount build copies it.

## ooz

`Code/Oodle/OodleDecoder*.cs` are a C# port of the Kraken, Mermaid/Selkie and Leviathan decompressors from ooz.

- Source: https://github.com/powzix/ooz
- Copyright (C) 2016, Powzix
- Licence: GNU General Public License, version 3 or later

The port keeps ooz's structure and names so it can be compared with the original line by line.

## Oodle

Oodle is a compression format by RAD Game Tools (Epic Games). This mount doesn't include or load any RAD/Epic code; it
decodes the format with the ooz port above.

## LegionPlus

`Code/RTech/SnowflakeDecoder.cs`, which decompresses interface images, is written anew from the decompiled decoder in
LegionPlus (`LP_rtech.cpp`). What some bits of an image's header mean was also read there.

- Source: https://github.com/shatyuka/LegionPlus
- Licence: GNU General Public License, version 3

## Facepunch sbox-mounts

`Assets/shaders/apex/apex_model.shader` is adapted from `r2_model.shader`, and the material and map lighting code follows
the approach of the Titanfall 2 support (`SourceEngine/Code/Formats/Respawn/`), in Facepunch's sbox-mounts. How particle
effects become s&box components (`Code/Loaders/Effect*.cs`, `Code/Components/EffectRope.cs`) follows its Source particles
(`SourceEngine/Code/Resource/Particle.cs`). Reading sound events and making s&box's of them (`Code/Formats/MilesEvent.cs`,
`Code/Loaders/Sound*.cs`) follows its Titanfall 2 sounds, for the shapes of curves among others. `Code/RTech/RTechDecoder.cs`
is adapted from its `RTechDecompressor.cs`.

- Source: https://github.com/Facepunch/sbox-mounts
- Copyright (c) 2025 Facepunch Studios Ltd
- Licence: MIT (s&box's open-source licence, as published with https://github.com/Facepunch/sbox-public)

Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated
documentation files (the "Software"), to deal in the Software without restriction, including without limitation the
rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and to permit
persons to whom the Software is furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all copies or substantial portions of the
Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE
WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR
COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR
OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
