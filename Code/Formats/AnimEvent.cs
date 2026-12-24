using System;

namespace ApexMount.Formats;

/// <summary>
/// Something an animation sequence does at a point in time (Respawn's <c>mstudioevent_t</c>, 0x14 bytes): a sound, an effect, a
/// footstep, a weapon's "ready to fire".
/// <list type="table">
/// <item><term>+0x00</term><description>f32 cycle, 0 to 1. NaN in sequences of one frame (all 280 in common.rpak are)</description></item>
/// <item><term>+0x04</term><description>i32 number, 0 when it goes by name (all but 73, which are 3002)</description></item>
/// <item><term>+0x08</term><description>i32 type, 0x400 when it goes by name (Source's AE_TYPE_NEWEVENTSYSTEM)</description></item>
/// <item><term>+0x0C</term><description>i32 use unknown, mostly 0; small bit values, nearly always on sounds and effects</description></item>
/// <item><term>+0x10</term><description>u16 off options</description></item>
/// <item><term>+0x12</term><description>u16 off name, e.g. <c>AE_CL_PLAYSOUND</c></description></item>
/// </list>
/// Offsets are from the event's start. Checked on common.rpak's 29,626 sequences: 18,271 have events, 113,296 in all. They aren't
/// sorted by time.
/// </summary>
public readonly record struct AnimEvent( float Cycle, int Id, int Type, int Extra, string Name, string Options )
{
	const int Size = 0x14;

	/// <summary>Reads a sequence's events, from its seqdesc. Those that aren't in it (none known) are left out.</summary>
	internal static AnimEvent[] Read( AnimRead.Window seqdesc )
	{
		var d = seqdesc.Need( 0x10 );
		var count = AnimRead.U16( d, 0x0C );
		if ( count == 0 )
			return [];
		var first = AnimRead.Off( d, 0x0E );
		d = seqdesc.Need( first + (long)count * Size );
		var events = new AnimEvent[Math.Clamp( (d.Length - first) / Size, 0, count )];
		for ( var i = 0; i < events.Length; i++ )
		{
			var at = first + i * Size;
			events[i] = new AnimEvent( AnimRead.F32( d, at ), AnimRead.I32( d, at + 0x04 ), AnimRead.I32( d, at + 0x08 ), AnimRead.I32( d, at + 0x0C ),
				Text( at, 0x12 ), Text( at, 0x10 ) );
		}
		return events;

		string Text( int at, int field )
		{
			var offset = at + AnimRead.Off( d, at + field );
			// As far as AnimRead.String reads.
			d = seqdesc.Need( offset + 512L );
			return AnimRead.String( d, offset ) ?? "";
		}
	}
}
