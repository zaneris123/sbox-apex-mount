using System;

namespace ApexMount.RadAudio;

/// <summary>One canonical prefix code, looked up by the next 11 bits of a stream.</summary>
internal sealed class RadAudioCode
{
	/// <summary>No code word is longer.</summary>
	public const int MaxLength = 11;

	/// <summary>The value and length of the word at the start of every 11 bits.</summary>
	public readonly short[] Values = new short[1 << MaxLength];
	public readonly byte[] Lengths = new byte[1 << MaxLength];

	/// <summary>A code from its values by word length, in code order. Every sequence of bits must start with a word.</summary>
	public RadAudioCode( params (int Length, int[] Values)[] groups )
	{
		int word = 0, lastLength = 0;
		foreach ( var (length, values) in groups )
		{
			word <<= length - lastLength;
			lastLength = length;
			foreach ( var value in values )
			{
				// Streams hold a word's first bit lowest, so its place in the table is the word reversed.
				var reversed = 0;
				for ( var i = 0; i < length; i++ )
					reversed |= (word >> (length - 1 - i) & 1) << i;
				for ( var i = reversed; i < Values.Length; i += 1 << length )
				{
					Values[i] = (short)value;
					Lengths[i] = (byte)length;
				}
				word++;
			}
		}
		if ( word != 1 << lastLength )
			throw new InvalidOperationException( "A RAD Audio code is incomplete." );
	}

	/// <summary>A code for the values 0, 1, 2..., from one hex digit of word length for each.</summary>
	public static RadAudioCode FromLengths( string lengths )
	{
		var groups = new List<(int, int[])>();
		for ( var length = 1; length <= MaxLength; length++ )
		{
			var values = Enumerable.Range( 0, lengths.Length ).Where( i => Convert.ToInt32( lengths[i].ToString(), 16 ) == length ).ToArray();
			if ( values.Length > 0 )
				groups.Add( (length, values) );
		}
		return new RadAudioCode( groups.ToArray() );
	}
}
