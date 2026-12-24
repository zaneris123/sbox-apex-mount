namespace ApexMount.Formats;

/// <summary>
/// Notes on the Apex Legends animation formats (RPak v8: <c>arig</c> v7, <c>aseq</c> v16, <c>asqd</c> v1). This class
/// has no code; it documents what <see cref="AnimRig"/>, <see cref="AnimSequence"/> and the track decoder read.
/// Offsets marked "u16 off" use the studiohdr encoding (<see cref="ModelAsset.DecodeOffset"/>) relative to the
/// structure they are in.
/// <para><b>aseq asset header (0x40):</b> +0x00 ptr seqdesc; +0x08 ptr name; +0x18 u16 count of +0x20 GUIDs (assets
/// referenced, usually prop models); +0x1C u32 streamed data size; +0x20 ptr GUIDs; +0x28/+0x30 ptrs to small unknown
/// blocks (a hash plus a few words). The streamed data is the asset's starpak entry, read raw.</para>
/// <para><b>seqdesc:</b> +0x00 u16 off label; +0x02 u16 off activity name; +0x04 u32 flags (<c>STUDIO_*</c>);
/// +0x08 i16 activity; +0x0A i16 activity weight; +0x0C u16 event count; +0x0E u16 off events (<see cref="AnimEvent"/>); +0x10 bbmin; +0x1C bbmax;
/// +0x28 u16 blend count; +0x2A u16 off animation index (blend count u16 offs to animdescs); +0x2C/+0x2E pose
/// parameter indices; +0x30 param start[2]; +0x38 param end[2]; +0x40 fade in; +0x44 fade out; +0x50 u16 off bone
/// weights (f32 per bone; equal to the animation index when absent); +0x54 u8 blend grid columns, +0x55 rows.</para>
/// <para><b>seqdesc, the rest</b> (from comparing the <c>ptpov_vinson</c> rig's 81 sequences; the struct itself ends at
/// 0x74, where its lists start): +0x48/+0x4A u16 values that look like entry/exit transition nodes (0, 1 or 4 seen);
/// +0x4C u32 (0 or 1); +0x52 u16 always 3; +0x58 u16 count / +0x5A u16 off and +0x60 u16 off / +0x62 u16 count are
/// two more lists (an empty list points at the end of the struct). The first was empty in every sequence seen; the
/// second held one 4 byte entry (a u16 off) only in <c>crouch</c>, likely an activity modifier. +0x6C/+0x70 i32 point
/// past the lists (to the strings). Sequence flags 0x80000 and 0x400000 occur, meaning unknown. None of these sequences
/// has autolayers: their composition comes from blend grids and from how the deltas were made (below).</para>
/// <para><b>Blend grids:</b> the animation index is row-major, <c>row * columns + column</c>; the columns follow the
/// pose parameter at +0x2C and the rows the one at +0x2E, from param start to end (0..1 seen). On weapon viewmodels the
/// columns are hip fire / aim down sights and the rows standing / crouched (<c>fire</c>: hip, ADS, crouched hip,
/// crouched ADS), so entry 0 is the default hip fire, standing pose.</para>
/// <para><b>Delta sequences</b> (flags 0x4, every animation delta): an animation's name records how the sequence
/// compiler made it, <c>&lt;source&gt;_dmx__&lt;options&gt;_&lt;hash&gt;</c>. A delta was made by subtracting a
/// reference: <c>ptpov_vinson_idle_dmx__loop_sub_ptpov_vinson_ads_in_dmx_41AF97A6</c> is <c>idle</c> minus frame 0 of
/// <c>ads_in</c>, a plain animation of the same rig (the ADS column subtracts <c>ads_out</c>, whose frame 0 is the
/// aimed pose). Some deltas don't name the reference (<c>jump_02_dmx__sub_BE3001D5</c>, <c>wind_effect_dmx__subspln</c>,
/// the one-frame <c>zeroanim</c>); their tracks are small offsets around the rest pose. A delta's channels decode from
/// zero (no bind pose), and it is applied per bone in local space as in Source: position added, rotation
/// <c>base * delta</c>, scale <c>base * (1 + delta)</c> (checked: <c>ads_in</c> frame 0 + <c>idle</c> frame 0 matches
/// the plain <c>crouch_to_idle_TEMP</c>'s last frame to 0.16 units on average, slightly better than
/// <c>delta * base</c>). Adding a delta to its own reference frame 0 gives back the animation as authored; the mount
/// does that (<c>ModelAnimations.DeltaReferences</c>) so these sequences play on their own.</para>
/// <para><b>animdesc (0x30):</b> +0x00 f32 fps; +0x04 u16 flags (1 looping, 4 delta, 0x20 all zeros); +0x06 u16
/// (bit 4: has frame movement); +0x08 i32 frames; +0x0C u16 off name; +0x0E u16 off frame movement (root motion, not
/// decoded); +0x18 u64 GUID of the <c>asqd</c> asset holding the in-pak data; +0x2A u16 off section table; +0x2C u16
/// end frames (16); +0x2E u16 frames per section (0 when unsectioned).</para>
/// <para><b>asqd:</b> 8 byte header, a pointer to the track data.</para>
/// <para><b>Sections:</b> unsectioned animations store all frames at asqd offset 0. Sectioned ones keep the last
/// <c>end</c> frames plus a copy of frame 0 at asqd offset 0; frames <c>[0, frames - end - 1]</c> are split into
/// sections of <c>sf</c> frames, each also storing the first frame of the next. The table holds one i32 per
/// section plus one more entry (an in-pak block with one static pose, use unknown): a value &gt;= 0 is an offset in
/// the asqd data, a negative value is <c>~offset</c> in the streamed data.</para>
/// <para><b>Section data:</b> bone flags, 6 bits per bone, LSB first, padded to 2 bytes (1 position, 2 rotation,
/// 4 scale; higher bits unused). Then one record per bone with flags: u16 <c>size:13 | animated:3</c> (4 position,
/// 2 rotation, 1 scale animated), then per present channel in the order position, rotation, scale:
/// static position = 3 half floats (absolute); animated position = f32 scale + track descriptor, value = bind
/// position + track * scale; static rotation = Quaternion64 (21 bit x/y/z, w sign in bit 63); animated rotation =
/// descriptor, Euler angles (x roll, y pitch, z yaw) in units of pi / 16384; static scale = 3 half floats; animated
/// scale = descriptor, value = bind scale + track * 100 / 32768. Bones without flags keep the bind pose.</para>
/// <para><b>Track descriptor (4 bytes):</b> u16 <c>offset:13 | mask:3</c> (4 x, 2 y, 1 z), u8 y offset, u8 z offset.
/// The x track starts at descriptor + offset, y at that + 2 * y offset, z at that + 2 * z offset. Missing components
/// are 0.</para>
/// <para><b>Tracks:</b> a run of blocks <c>u8 type, u8 frames</c>: 0 = raw i16 per frame; 1 = i16 first value then
/// i8 offsets from it (padded to 2 bytes); 2..7 = i16 base and <c>type - 2</c> i16 polynomial coefficients in
/// <c>x = i / (frames - 1)</c>; 8..19 = base, <c>(type - 8) % 6</c> coefficients and a per-frame residual of 2 bits
/// (8..13) or 4 bits (14..19), packed LSB first in whole u16s, worth <c>2r + 1 - 2^bits</c>. Values wrap as i16.</para>
/// <para><b>arig asset header (0x28):</b> +0x00 ptr studiohdr (bones as in models; some rigs store bind positions
/// at 1/100 scale); +0x08 ptr name; +0x12 u16 sequence count; +0x18 ptr sequence GUIDs.</para>
/// </summary>
public static class AnimSequenceFormat
{
}
