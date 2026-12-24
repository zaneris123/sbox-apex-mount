using System;

namespace ApexMount;

/// <summary>
/// One decoded animation for <see cref="ModelBuilder.AddAnimation"/>: per frame, one parent-local transform per model bone
/// (in <see cref="IModelSource.Bones"/> order). Checked in the editor: <c>AnimationBuilder.AddFrame</c> takes parent-local
/// transforms (a child given local (10,0,0) under a root at (5,0,3) yawed 90 ended up at model (5,10,3)).
/// <para>Stored compactly: bones listed in <see cref="Animated"/> have one transform per frame in <see cref="Samples"/>
/// (<c>[frame * Animated.Length + i]</c>); every other bone has <see cref="Base"/> in all frames. <see cref="GetFrame"/>
/// gives the full frame.</para>
/// </summary>
public sealed record ModelAnimationData( string Name, float Fps, bool Looping, bool Delta, int FrameCount, Transform[] Base, int[] Animated, Transform[] Samples )
{
	/// <summary>What happens during it, or null when nothing does.</summary>
	public ModelSequenceData.Event[] Events { get; init; }

	/// <summary>Writes frame <paramref name="frame"/> (one transform per bone) into <paramref name="pose"/>.</summary>
	public void GetFrame( int frame, Transform[] pose )
	{
		Base.CopyTo( pose, 0 );
		var row = frame * Animated.Length;
		for ( var i = 0; i < Animated.Length; i++ )
			pose[Animated[i]] = Samples[row + i];
	}
}
