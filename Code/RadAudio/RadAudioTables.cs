using System;

namespace ApexMount.RadAudio;

/// <summary>
/// The constants of RAD Audio as Apex uses it: its codes and the layout of its frequency bands. All were worked out by
/// comparing the sounds' data with recordings of the same sounds.
/// </summary>
internal static class RadAudioTables
{
	/// <summary>A run word that ends the first channel's coefficients.</summary>
	public const int EndOfChannel = 9999;

	/// <summary>A run of zeros with no coefficient after it.</summary>
	public const int LastRun = 240;

	/// <summary>From this run on, two more bits of its length follow later.</summary>
	public const int FirstWideRun = 60;

	/// <summary>Stands for a size of 8 or more that follows later.</summary>
	public const int BigSize = -8;

	/// <summary>The bands from this one on are cut in pieces of <see cref="PieceWidth"/> bins, with energies of their own.</summary>
	public const int FirstWideBand = 12;
	public const int PieceWidth = 16;

	/// <summary>Bands below this level send nothing.</summary>
	public const int LowestLevel = -1;

	/// <summary>The most bands, and pieces of them, that any layout has.</summary>
	public const int MaxBands = 21;
	public const int MaxSplits = 40;

	/// <summary>Step from one band's level to the next.</summary>
	public static readonly RadAudioCode LevelStep = new(
		(2, [0, 1, -1]),
		(3, [-2]),
		(5, [2, -3]),
		(6, [3, -4]),
		(8, [4, -5]),
		(9, [5, -6]),
		(10, Join( Range( 6, 4 ), Range( -11, 5 ) )),
		(11, Join( Range( 10, 12 ), Range( -21, 10 ) )) );

	/// <summary>Energy of a 16-bin piece against the rest of its band.</summary>
	public static readonly RadAudioCode Split = new(
		(2, [0, 1]),
		(3, [-1, 2]),
		(4, [-2, 3]),
		(5, [4]),
		(6, [-3, 5, 6]),
		(7, [7]),
		(8, [8]),
		(9, [9]),
		(10, Join( [-4], Range( 10, 16 ) )),
		(11, Join( Range( -12, 8 ), Range( 26, 26 ) )) );

	/// <summary>The second channel's level against the first's, band by band.</summary>
	public static readonly RadAudioCode LevelDifference = new(
		(1, [0]),
		(2, [1]),
		(3, [-1]),
		(4, [2]),
		(5, [-2]),
		(7, [3, -3]),
		(8, [4, -4]),
		(9, [5, 6, -6, -5]) );

	/// <summary>The second channel's split values and band numbers against the first's.</summary>
	public static readonly RadAudioCode SplitDifference = new(
		(1, [0]),
		(2, [1]),
		(3, [-1]),
		(5, [2, -2]),
		(6, [3, -3]),
		(8, [4]),
		(9, [-4]),
		(10, [5]),
		(11, Join( Range( 6, 25 ), Range( -29, 25 ) )) );

	/// <summary>Zeros before the next nonzero coefficient. From <see cref="FirstWideRun"/> on a word stands for four lengths, and two more bits follow later.</summary>
	public static readonly RadAudioCode Run = new(
		(1, [0]),
		(3, [1]),
		(4, [2, 3]),
		(5, [4, 5]),
		(6, [6, 7, 8]),
		(7, [9, 10, 11, EndOfChannel]),
		(8, Range( 12, 10 )),
		(9, Join( Range( 22, 6 ), Range( 32, 4 ), [64, 68] )),
		(10, Join( Range( 28, 4 ), Range( 36, 7 ), Range( 48, 4 ), [60, 72, 76, 80, 84, 88, 96, 100, 112] )),
		(11, Join( Range( 43, 5 ), Range( 52, 8 ), [92, 104, 108], Range( 116, 31, 4 ), [LastRun] )) );

	/// <summary>Sizes of 8 and more (a signed byte).</summary>
	public static readonly RadAudioCode BigFine = new(
		(3, [8, 9, -9, -8]),
		(4, [10, -10]),
		(5, [11, 12, -12, -11]),
		(6, [13, 14, 15, -15, -14, -13]),
		(7, [16, 17, -16]),
		(8, [18, 19, -19, -18, -17]),
		(9, [20, 21, -21, -20]),
		(10, [22, -23, -22]),
		(11, Join( Range( 23, 105 ), Range( -128, 105 ) )) );

	/// <summary>Sizes of 8 and more in frames of mode 3.</summary>
	public static readonly RadAudioCode BigCoarse = new(
		(3, [8, -8]),
		(4, [9, 10, 11, -10, -9]),
		(5, [12, 13, -13, -12, -11]),
		(6, [14, 15, 16, -16, -15, -14]),
		(7, [17, 18, 19, -19, -18, -17]),
		(8, [20, 21, 22, -22, -21, -20]),
		(9, Join( Range( 23, 4 ), Range( -25, 3 ) )),
		(10, Join( Range( 27, 3 ), Range( -30, 5 ) )),
		(11, Join( Range( 30, 98 ), Range( -128, 98 ) )) );

	/// <summary>
	/// Which of 8 coefficients are nonzero, one bit each: bins 0-63 of modes 0 and 1; bins 128 up (mode 2: 64 up); the block
	/// after those. Written as the word length of each of the 256 values, in hex.
	/// </summary>
	public static readonly RadAudioCode[] Maps =
	[
		RadAudioCode.FromLengths(
			"bbbbbbbbbbbbbbbabbbbbbbabbbabaa8bbbbbbbabbbabaa8bbbabaa8baa8a897" +
			"bbbbbbbabbbabaa8bbbabaa8baa8a887bbbabaa8baa8a886baa8a887a8868675" +
			"bbbbbbbabbbabaa8bbbabaa8baa8a886bbbabaa8baa8a887baa8a897a8878675" +
			"bbbabaa8bba8a887baa8a886a8878775baa8a886a8868765a887876587757553" ),
		RadAudioCode.FromLengths(
			"2778688968898999788989998999999978898999899999998999999999999998" +
			"6889899989999999899999999999999889999999999999989999999899989887" +
			"6889899989999999899999999999999889999999999999989999999899989887" +
			"8999999999999998999999989998988799999998988898879998988798878776" ),
		RadAudioCode.FromLengths(
			"abbbbbb9bbb9b999bba9b999b9999998bbb9b999b9999998b999999899989887" +
			"bbb9b999b9999998b999999899989887b9999998999898879998988798878775" +
			"bbb9a999b9999998b999999899989887b9999998999898879998988798878775" +
			"b999999899989887999898879887877599989887988787759887877587767554" ),
	];

	/// <summary>Two signed sizes 1-7, or -8 for one given later. Packed as (first + 8) * 16 + second + 8.</summary>
	public static readonly RadAudioCode PairsFine = PairCode(
		(3, "-1,-1 1,-1 -1,1 1,1"),
		(5, "1,-2 -2,-1 2,-1 -2,1 2,1 -1,2"),
		(6, "-1,-2 1,2"),
		(7, "-1,-3 1,-3 -2,-2 2,-2 -3,-1 3,-1 -3,1 3,1 -2,2 2,2 -1,3 1,3"),
		(8, "-2,-3 2,-3 -3,-2 3,-2 -4,-1 4,1 -3,2 3,2 -2,3 2,3 1,4"),
		(9, "-1,-8 1,-8 -1,-5 -2,-4 -1,-4 1,-4 2,-4 -3,-3 3,-3 -4,-2 4,-2 -8,-1 4,-1 -8,1 -4,1 5,1 -4,2 4,2 -3,3 3,3 " +
			"-2,4 -1,4 2,4 1,5"),
		(10, "-2,-8 2,-8 -1,-6 1,-6 -2,-5 1,-5 2,-5 -3,-4 3,-4 -8,-3 -4,-3 4,-3 -8,-2 -5,-2 5,-2 -6,-1 -5,-1 5,-1 6,-1 -6,1 " +
			"-5,1 6,1 -8,2 -5,2 5,2 -4,3 4,3 -3,4 3,4 -2,5 -1,5 2,5 -1,6 1,6") );

	/// <summary>The same for frames of modes 2 and 3.</summary>
	public static readonly RadAudioCode PairsCoarse = PairCode(
		(3, "-1,-1 1,-1 -1,1 1,1"),
		(5, "1,-2 2,-1 -2,1"),
		(6, "-1,-2 -2,-1 2,1 -1,2 1,2"),
		(7, "-1,-3 1,-3 -2,-2 2,-2 -3,-1 3,-1 -3,1 3,1 -2,2 2,2 -1,3 1,3"),
		(8, "-8,-8 -1,-8 1,-8 -1,-4 1,-4 -2,-3 2,-3 -3,-2 3,-2 -8,-1 -4,-1 4,-1 -8,1 -4,1 4,1 -3,2 3,2 -2,3 2,3 -1,4 " +
			"1,4"),
		(9, "-3,-8 -2,-8 2,-8 3,-8 -1,-5 1,-5 -2,-4 2,-4 -8,-3 -3,-3 3,-3 -8,-2 -4,-2 4,-2 -5,-1 5,-1 -5,1 5,1 -8,2 -4,2 " +
			"4,2 -8,3 -3,3 3,3 -2,4 2,4 -1,5 1,5"),
		(10, "-5,-8 -4,-8 4,-8 5,-8 -1,-7 1,-7 -1,-6 1,-6 2,-6 -8,-5 -2,-5 2,-5 3,-5 -8,-4 -3,-4 3,-4 4,-4 -4,-3 4,-3 5,-3 " +
			"-6,-2 -5,-2 5,-2 6,-2 -7,-1 -6,-1 6,-1 7,-1 -7,1 -6,1 6,1 7,1 -6,2 -5,2 5,2 6,2 -4,3 4,3 -8,4 -3,4 " +
			"3,4 -8,5 -2,5 2,5 -1,6 1,6 -1,7 1,7") );

	/// <summary>
	/// The log2 amplitude of a piece against the mean of the rest of its band, by pieces left (2-9) and split value counted from
	/// First. Measured on many sounds, so approximate.
	/// </summary>
	static readonly (int First, float[] Values)[] SplitRatio =
	[
		(-8, [-3.54f, -2.67f, -2.11f, -1.68f, -1.29f, -0.82f, -0.52f, -0.27f, 0, 0.26f, 0.53f, 0.82f, 1.14f, 1.49f, 1.88f, 2.34f, 2.86f, 3.36f]),
		(-8, [-4.75f, -3.43f, -2.57f, -1.98f, -1.56f, -1.15f, -0.76f, -0.40f, -0.08f, 0.21f, 0.41f, 0.57f, 0.76f, 0.95f, 1.15f, 1.35f, 1.56f, 1.78f, 2.01f, 2.25f, 2.51f, 2.81f, 3.14f, 3.54f, 4.04f, 4.64f]),
		(-4, [-1.39f, -0.81f, -0.33f, 0, 0.25f, 0.45f, 0.65f, 0.84f, 1.02f, 1.13f, 1.25f, 1.41f, 1.52f, 1.60f, 1.70f, 1.82f, 1.95f]),
		(-4, [-2.18f, -1.36f, -0.70f, -0.23f, 0.10f, 0.37f, 0.60f, 0.80f, 0.98f, 1.17f, 1.31f, 1.47f, 1.58f, 1.70f, 1.83f, 1.97f, 2.10f, 2.23f]),
		(-4, [-3.31f, -1.82f, -1.00f, -0.45f, -0.03f, 0.30f, 0.57f, 0.82f, 1.02f, 1.20f, 1.36f, 1.55f, 1.68f, 1.83f, 1.96f, 2.09f, 2.27f]),
		(-4, [-3.92f, -2.27f, -1.29f, -0.63f, -0.13f, 0.26f, 0.58f, 0.85f, 1.08f, 1.29f, 1.47f, 1.67f, 1.84f, 1.96f, 2.14f, 2.25f, 2.40f, 2.57f]),
		(-4, [-3.89f, -2.36f, -1.41f, -0.76f, -0.27f, 0.12f, 0.45f, 0.74f, 1.00f, 1.23f, 1.44f, 1.63f, 1.80f, 1.95f, 2.11f, 2.27f, 2.43f, 2.55f, 2.73f, 2.84f]),
		(-4, [-3.77f, -2.32f, -1.40f, -0.79f, -0.34f, 0.02f, 0.31f, 0.57f, 0.78f, 0.99f, 1.17f, 1.34f, 1.50f, 1.65f, 1.79f, 1.93f, 2.07f, 2.19f, 2.32f, 2.44f, 2.57f, 2.71f, 2.80f, 2.96f, 3.08f, 3.19f])
	];

	/// <summary>The band edges of short frames, in bins.</summary>
	public static readonly int[] ShortEdges = [0, 1, 2, 3, 4, 6, 8, 10, 12, 16, 20, 24, 28, 32, 48, 64, 80, 112];

	/// <summary>
	/// The share of a band's level left in the coefficients that weren't sent, by how many of 16 were, and the matching size of
	/// those that were. Measured.
	/// </summary>
	public static readonly float[] UnsentLevel = [1, .71f, .64f, .62f, .58f, .54f, .49f, .44f, .39f, .36f, .33f, .30f, .26f, .24f, .22f, .20f, 0];
	public static readonly float[] SentGain = [0, .79f, .84f, .86f, .88f, .92f, .95f, .97f, .99f, 1, 1, 1, 1, 1, 1, 1, 1];

	static readonly RadAudioLayout[] Layouts =
	[
		new()
		{
			Rate = 48000,
			LongEdges = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 240, 288, 336, 480, 640, 800],
			LongFine = PerBand( (8, [-1, -1, 3, 9, 15]), (4, [-1, -1, 2, 8, 15]), (4, [-1, -1, 0, 7, 15]), (4, [-1, -1, 2, 11]) ),
			ShortFine = PerBand( (4, null), (4, [-1, 5, 16]), (4, [-1, 4, 16]), (4, [-1, 2]), (1, [-1, 5]) ),
			LowShortFine = new() { [0x1A] = [-1, 6, 16], [0x24] = [-1, -1, 6, 14], [0x2A] = [-1, -1, -1, 7, 17] },
		},
		new()
		{
			Rate = 44100,
			LongEdges = [0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 304, 368, 512, 672, 864],
			LongFine = PerBand( (4, [-1, -1, 2, 7, 13, 18]), (4, [-1, -1, 1, 7, 13, 18]), (4, [-1, -1, 0, 6, 12]), (4, [-1, -1, -1, 5, 12]),
				(4, [-1, -1, 0, 8]), (1, [-1, -1, 3, 11]) ),
			ShortFine = PerBand( (4, null), (4, [-1, 3, 13]), (4, [-1, 2, 13]), (4, [-1, -1, 12]), (1, [-1, 3, 14]) ),
			LowShortFine = new() { [0x1A] = [-1, 4, 13], [0x24] = [-1, -1, 4, 12], [0x2A] = [-1, -1, -1, 4, 13] },
		},
	];

	/// <summary>The layout for a sample rate, or null when it isn't known.</summary>
	public static RadAudioLayout FindLayout( int rate ) => Layouts.FirstOrDefault( x => x.Rate == rate );

	/// <summary>The log2 amplitude of a piece against the mean of the rest of its band.</summary>
	public static double GetSplitRatio( int piecesLeft, int split )
	{
		var (first, values) = SplitRatio[Math.Min( piecesLeft, 9 ) - 2];
		var index = split - first;
		if ( index < 0 )
			return values[0] + index * (values[1] - values[0]);
		return index < values.Length ? values[index] : values[^1] + (index - values.Length + 1) * 0.12;
	}

	static int[] Range( int first, int count, int step = 1 ) => Enumerable.Range( 0, count ).Select( i => first + i * step ).ToArray();

	static int[] Join( params int[][] parts ) => parts.SelectMany( x => x ).ToArray();

	static int[][] PerBand( params (int Count, int[] Levels)[] groups ) => groups.SelectMany( x => Enumerable.Repeat( x.Levels, x.Count ) ).ToArray();

	/// <summary>The code of a pair of sizes, from its words of up to 10 bits. All other pairs have 11.</summary>
	static RadAudioCode PairCode( params (int Length, string Pairs)[] known )
	{
		static int Pack( int first, int second ) => (first + 8) * 16 + second + 8;

		var groups = new List<(int, int[])>();
		foreach ( var (length, pairs) in known )
			groups.Add( (length, pairs.Split( ' ' ).Select( x => x.Split( ',' ) ).Select( x => Pack( int.Parse( x[0] ), int.Parse( x[1] ) ) ).ToArray()) );

		var used = groups.SelectMany( x => x.Item2 ).ToHashSet();
		var rest = new List<int>();
		for ( var second = -8; second < 8; second++ )
			for ( var first = -8; first < 8; first++ )
				if ( first != 0 && second != 0 && !used.Contains( Pack( first, second ) ) )
					rest.Add( Pack( first, second ) );
		groups.Add( (11, rest.ToArray()) );
		return new RadAudioCode( groups.ToArray() );
	}
}

/// <summary>What depends on a sound's sample rate.</summary>
internal sealed class RadAudioLayout
{
	public int Rate { get; init; }

	/// <summary>The band edges of long frames, in bins.</summary>
	public int[] LongEdges { get; init; }

	/// <summary>By band: the levels from which 1, 2, 3... bits of fine level are sent.</summary>
	public int[][] LongFine { get; init; }

	/// <summary>The same for short frames. Null for the bands that <see cref="LowShortFine"/> is about.</summary>
	public int[][] ShortFine { get; init; }

	/// <summary>The same for a short frame's lowest bands, by a setting in the sound's header.</summary>
	public Dictionary<int, int[]> LowShortFine { get; init; }
}
