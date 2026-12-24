using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace ApexMount.Formats;

/// <summary>

/// <summary>
/// The part of a DXIL shader (a "shdr" asset's bytecode) that decides where material textures are sampled, read from the
/// shader's code: the coordinates of every sample of a material texture register (pixel shaders), every TEXCOORD
/// output (vertex shaders), and which bytes of the uber constant buffer (<c>CBufUberStaticSingular</c>) the code reads.
/// <para>
/// The DXIL part of Respawn's shaders is a full LLVM 3.7 bitcode module, function body included. It is read here into a
/// small expression graph that <see cref="ShaderUvEvaluator"/> evaluates with a material's constants, which works for
/// every way Respawn's shader variants build texture coordinates (a static matrix, a rotation about a half-float
/// pivot, scrolling with <c>c_gameTime</c>) without matching each variant's code.
/// </para>
/// </summary>
public sealed partial class DxilShader
{
	/// <summary>Graph node kinds.</summary>
	internal enum Kind : byte { Unknown, Constant, Input, UberConstant, Time, Binary, Cast, Compare, Select, Phi, DxOp, CameraOrigin, ObjectMatrix, TextureChannel }

	/// <summary>Result type classes: floats, integers of a width, or anything else.</summary>
	internal enum ValueType : byte { Other, F16, F32, F64, I1, I8, I16, I32, I64 }

	internal Kind[] Kinds;
	internal ValueType[] Types;
	internal int[] Codes;
	internal long[] Immediates;
	internal int[][] Operands;
	internal string[] InputNames;

	/// <summary>Texture registers below this are material texture slots; the shaders' global textures (shadow maps,
	/// cubemaps, lightmaps) are bound from t40 up.</summary>
	const int MaterialRegisters = 32;

	/// <summary>
	/// Pixel shader: texture register (space 0) to the (u, v) node pairs of each sample of it, and which channels the code
	/// takes from that sample (bit 0 red to bit 3 alpha).
	/// </summary>
	internal readonly Dictionary<int, List<(int U, int V, int Channels)>> Samples = new();

	/// <summary>A sample's channels when only its alpha is read, or only its red.</summary>
	internal const int AlphaOnly = 8, RedOnly = 1;

	/// <summary>Vertex shader: TEXCOORD output (semantic, semantic index, component) to its node.</summary>
	internal readonly Dictionary<(string Semantic, int Index, int Component), int> Outputs = new();

	/// <summary>Byte offsets into <c>CBufUberStaticSingular</c> that the code reads.</summary>
	public HashSet<int> UberOffsetsRead { get; } = new();

	/// <summary>
	/// The pixel shader's z-up blend (its second layer goes where the surface faces up, c_zUpBlending*) takes the
	/// normal-mapped normal, not only the mesh's: what it subtracts c_zUpBlendingMin from depends on a texture sample.
	/// </summary>
	public bool ZUpBlendUsesNormalMap { get; private set; }

	/// <summary>
	/// The pixel shader asks which side it draws (SV_IsFrontFace). Every lit one that does turns the mesh's normal over on
	/// the back, and does nothing else with it.
	/// </summary>
	public bool ReadsFrontFace { get; private set; }

	/// <summary>
	/// The pixel shader multiplies the albedo by the mesh's vertex colour, not only the opacity by its alpha: it reads the
	/// colour channels of TEXCOORD3, where the vertex shaders pass it.
	/// </summary>
	public bool ReadsVertexColor { get; private set; }

	/// <summary>True for a pixel shader (program kind 0), false for a vertex shader.</summary>
	public bool IsPixelShader { get; private set; }

	/// <summary>Reads a DXBC container's DXIL part, or returns null when it can't be read (no DXIL, unknown records).</summary>
	public static DxilShader Read( byte[] container )
	{
		try
		{
			// The DXIL part has the code but its resource names are stripped; the STAT part (the same module without
			// function bodies) has the names.
			if ( Bitcode( container, "DXIL", out var kind ) is not { } code || Bitcode( container, "STAT", out _ ) is not { } stat )
				return null;
			var names = new DxilModuleReader( stat );
			if ( !names.Parse( false ) )
				return null;
			var reader = new DxilModuleReader( code );
			if ( !reader.Parse( true ) )
				return null;
			var shader = new DxilShader { IsPixelShader = kind == 0 };
			return reader.Build( shader, names.Resources() ) ? shader : null;
		}
		catch ( InvalidDataException )
		{
			return null;
		}
		catch ( IndexOutOfRangeException )
		{
			return null;
		}
		catch ( ArgumentOutOfRangeException )
		{
			return null;
		}
	}

	/// <summary>The material textures a shader container names: register (space 0) to name. Null when it can't be read.</summary>
	public static Dictionary<int, string> ReadTextureNames( byte[] container )
	{
		if ( Bitcode( container, "STAT", out _ ) is not { } stat )
			return null;
		var module = new DxilModuleReader( stat );
		if ( !module.Parse( false ) )
			return null;
		var names = new Dictionary<int, string>();
		foreach ( var ((kind, _), (name, space, register)) in module.Resources() )
			if ( kind == 0 && space == 0 )
				names.TryAdd( register, name );
		return names;
	}

	/// <summary>Where the constants of a shader container's constant buffer of this size are: name to byte offset, or null.</summary>
	public static Dictionary<string, int> ReadConstantOffsets( byte[] container, int size )
	{
		if ( Bitcode( container, "STAT", out _ ) is not { } stat )
			return null;
		var module = new DxilModuleReader( stat );
		return module.Parse( false ) ? module.StructMembers( size ) : null;
	}

	/// <summary>The LLVM bitcode of a DXIL program part (DXIL or STAT) and its shader kind (0 pixel, 1 vertex, ...), or null.</summary>
	static byte[] Bitcode( byte[] container, string part, out uint kind )
	{
		kind = uint.MaxValue;
		// Program header: u32 version and kind, u32 size in dwords, "DXIL", u32 dxil version, u32 bitcode offset, u32 bitcode size.
		var program = ShaderSetReflection.FindDxbcPart( container, part );
		if ( program == null || program.Length < 24 || Encoding.ASCII.GetString( program, 8, 4 ) != "DXIL" )
			return null;
		kind = BinaryPrimitives.ReadUInt32LittleEndian( program ) >> 16;
		var offset = 8 + BinaryPrimitives.ReadInt32LittleEndian( program.AsSpan( 16 ) );
		var size = BinaryPrimitives.ReadInt32LittleEndian( program.AsSpan( 20 ) );
		return offset < 0 || size < 0 || offset + (long)size > program.Length ? null : program.AsSpan( offset, size ).ToArray();
	}
}
