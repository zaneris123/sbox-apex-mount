using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace ApexMount.Formats;

/// <summary>One animation of a sprite: the layers of its texture array to show, one after another.</summary>
public readonly record struct SpriteSequence( int[] Layers, bool Loops );

/// <summary>
/// What a particle material ("matl" with sprite card data at 0xB8) draws sprites with. Its texture is a texture array when
/// it's animated or has variants, and a texture animation asset ("txan" v1, its GUID at 0xA8) says which layers make up each
/// sequence.
/// <para>
/// The sprite card data is <c>CBufSpriteCard</c> of the shaders' reflection, 0x10 bytes after where the pointer goes.
/// The pixel shaders write <c>texture * vertex color * c_overbrightFactor * alpha</c>, and hide what's behind it by alpha unless
/// the material is additive (bit 4 of the flags; on the same materials whose <c>c_fogColorFactor</c> is 0). With a
/// <c>colorRampTexture</c> the texture's value picks the color from the ramp. With one channel that's the alpha too; with four
/// the value is the alpha or the red (<see cref="RampChannels"/>).
/// </para>
/// <para>
/// txan: pointer to its sequences (12 bytes each: u16 first slot, u16 slot count, float duration, u16 flags with 1 for
/// looping) and to its slots (u8, the texture's layer), then the u32 sequence count.
/// </para>
/// </summary>
public sealed class SpriteMaterial
{
	const int AnimationOffset = 0xA8;
	const int CardOffset = 0xB8;
	const int CardDataOffset = 0x10;
	const int CardDepthFeatherScale = 0x20;
	const int CardOverbright = 0x24;
	const uint AdditiveFlag = 4;
	const int SequenceSize = 12;
	const int MaxSequences = 256;

	public string Name { get; }
	public ulong TextureGuid { get; }

	/// <summary>The texture that has the colors for the values of <see cref="TextureGuid"/>, or 0.</summary>
	public ulong RampGuid { get; }

	/// <summary>
	/// What the shader takes from <see cref="TextureGuid"/> when there is a ramp, bit 0 red to bit 3 alpha: alpha alone is value
	/// and opacity, red is the value with alpha as the opacity, or with none. 0 when it's not known.
	/// </summary>
	public int RampChannels { get; }

	/// <summary>The bit of <see cref="RampChannels"/> for alpha.</summary>
	public const int AlphaChannel = 8;

	public bool IsAdditive { get; }
	public float Overbright { get; } = 1;

	/// <summary>How far in front of something it's drawn in full, fading out closer to it. 0 when it doesn't.</summary>
	public float DepthFeather { get; }

	/// <summary>Bends what's behind it instead of having a picture of its own (heat, shock waves).</summary>
	public bool IsRefraction { get; }

	/// <summary>Its sequences, by number. One with the first layer when it isn't animated.</summary>
	public IReadOnlyList<SpriteSequence> Sequences { get; } = [new SpriteSequence( [0], false )];

	/// <param name="lookup">Finds an asset of any pak by GUID.</param>
	public static SpriteMaterial Read( RPak pak, RPak.Asset asset, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup ) => new( pak, asset, lookup );

	SpriteMaterial( RPak pak, RPak.Asset asset, Func<ulong, (RPak Pak, RPak.Asset Asset)?> lookup )
	{
		var material = MaterialAsset.Read( pak, asset );
		Name = material.Name;
		var names = ShaderSetReflection.GetTextureSlotNames( material.ShaderSetGuid, lookup ) ?? [];
		ulong Texture( string name )
		{
			foreach ( var (slot, n) in names )
				if ( n == name && slot < material.TextureGuids.Length )
					return material.TextureGuids[slot];
			return 0;
		}
		TextureGuid = Texture( "albedoTexture" );
		RampGuid = Texture( "colorRampTexture" );
		if ( RampGuid != 0 && ShaderSetReflection.GetShaders( material.ShaderSetGuid, lookup ).Pixel is { } shader )
			foreach ( var (slot, name) in names )
				if ( name == "albedoTexture" && shader.Samples.TryGetValue( slot, out var samples ) )
					foreach ( var sample in samples )
						RampChannels |= sample.Channels;
		IsRefraction = names.ContainsValue( "refractTexture" );
		IsAdditive = (material.Flags & AdditiveFlag) != 0;

		var card = pak.ReadPointer( asset.Header, CardOffset );
		if ( card is { Index: 0, Offset: 0 } )
			return;
		var data = pak.Read( card with { Offset = card.Offset + CardDataOffset }, CardOverbright + 4 );
		Overbright = BinaryPrimitives.ReadSingleLittleEndian( data.AsSpan( CardOverbright ) );
		var feather = BinaryPrimitives.ReadSingleLittleEndian( data.AsSpan( CardDepthFeatherScale ) );
		DepthFeather = float.IsFinite( feather ) && feather > 0 ? 1 / feather : 0;

		var animation = BinaryPrimitives.ReadUInt64LittleEndian( pak.Read( asset.Header with { Offset = asset.Header.Offset + AnimationOffset }, 8 ) );
		if ( animation != 0 && lookup( animation ) is { } a && a.Asset.TypeName == "txan" && ReadSequences( a.Pak, a.Asset ) is { Length: > 0 } sequences )
			Sequences = sequences;
	}

	static SpriteSequence[] ReadSequences( RPak pak, RPak.Asset asset )
	{
		var count = BinaryPrimitives.ReadInt32LittleEndian( pak.Read( asset.Header with { Offset = asset.Header.Offset + 0x10 }, 4 ) );
		if ( count is < 0 or > MaxSequences )
			throw new InvalidDataException( $"A texture animation with {count} sequences." );
		var data = pak.Read( pak.ReadPointer( asset.Header, 0 ), count * SequenceSize );
		ushort Short( int sequence, int offset ) => BinaryPrimitives.ReadUInt16LittleEndian( data.AsSpan( sequence * SequenceSize + offset ) );
		var used = Enumerable.Range( 0, count ).Select( i => Short( i, 0 ) + Short( i, 2 ) ).DefaultIfEmpty().Max();
		var slots = pak.Read( pak.ReadPointer( asset.Header, 8 ), used );
		return Enumerable.Range( 0, count )
			.Select( i => new SpriteSequence( slots.Skip( Short( i, 0 ) ).Take( Math.Max( 1, (int)Short( i, 2 ) ) ).Select( s => (int)s ).ToArray(), (Short( i, 8 ) & 1) != 0 ) )
			.ToArray();
	}
}
