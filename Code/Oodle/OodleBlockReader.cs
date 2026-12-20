using System;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Oodle;

/// <summary>
/// Random access to an Oodle stream made of independently compressed blocks (Apex compresses its paks in 16 MiB blocks).
/// The block boundaries in the compressed data are found by walking the quantum headers, without decoding anything,
/// and blocks are then decoded on demand and cached.
/// </summary>
public sealed class OodleBlockReader
{
	private readonly Func<long, int, byte[]> _read;
	private readonly long _dstLength;
	private readonly int _blockSize;
	private readonly long[] _blockSrc;
	private readonly long _srcEnd;
	private readonly Dictionary<int, Lazy<byte[]>> _inFlight = new();

	// Decompressed blocks of every open pak share one budget, most recently used first, instead of each pak keeping its
	// own: a map load opens a dozen paks, and per-pak caches of 16 MiB blocks added up to gigabytes that stayed resident.
	private static readonly LinkedList<(OodleBlockReader Reader, int Index, byte[] Data)> SharedCache = new();
	private static long _cachedBytes;
	/// <summary>The shared budget for decompressed blocks, in bytes (24 blocks of 16 MiB).</summary>
	public static long CacheBudget { get; set; } = 24L * 0x1000000;
	/// <summary>Bytes of decompressed blocks currently cached, over all paks.</summary>
	public static long CachedBytes { get { lock ( SharedCache ) return _cachedBytes; } }

	/// <summary>Drops this reader's cached blocks (its pak was closed).</summary>
	public void ReleaseCache()
	{
		lock ( SharedCache )
		{
			for ( var node = SharedCache.First; node != null; )
			{
				var next = node.Next;
				if ( node.Value.Reader == this )
				{
					_cachedBytes -= node.Value.Data.Length;
					SharedCache.Remove( node );
				}
				node = next;
			}
		}
	}

	public long Length => _dstLength;
	public int BlockSize => _blockSize;
	public int BlockCount => _blockSrc.Length;

	/// <param name="read">Reads <c>count</c> bytes of the compressed file at an absolute position.</param>
	public OodleBlockReader( Func<long, int, byte[]> read, long srcOffset, long srcLength, long dstLength, int blockSize = 0x1000000 )
	{
		_read = read;
		_dstLength = dstLength;
		_blockSize = blockSize;
		_srcEnd = srcOffset + srcLength;

		var blocks = (int)((dstLength + blockSize - 1) / blockSize);
		_blockSrc = new long[blocks];

		// Walk the stream: a 2 byte stream header every 256 KiB of output, then quantum headers giving compressed sizes.
		var src = srcOffset;
		long dst = 0;
		var uncompressed = false;
		var useChecksums = false;
		while ( dst < dstLength )
		{
			if ( dst % blockSize == 0 )
				_blockSrc[dst / blockSize] = src;

			var hdr = read( src, 6 );
			if ( (dst & 0x3FFFF) == 0 )
			{
				if ( (hdr[0] & 0xF) != 0xC )
					throw new InvalidDataException( $"Oodle: bad stream header at {src}." );
				uncompressed = ((hdr[0] >> 6) & 1) != 0;
				useChecksums = (hdr[1] >> 7) != 0;
				src += 2;
				hdr = read( src, 6 );
			}

			var blockLeft = blockSize - dst % blockSize;
			var step = (int)Math.Min( Math.Min( 0x40000, dstLength - dst ), blockLeft );
			if ( uncompressed )
			{
				src += step;
			}
			else
			{
				var v = (uint)((hdr[0] << 16) | (hdr[1] << 8) | hdr[2]);
				var size = v & 0x3FFFF;
				if ( size != 0x3ffff )
					src += (useChecksums ? 6 : 3) + size + 1;
				else if ( (v >> 18) == 1 )
					src += 4; // memset quantum
				else
					throw new InvalidDataException( $"Oodle: unsupported quantum header at {src}." );
			}
			dst += step;
		}
		if ( src != _srcEnd )
			throw new InvalidDataException( $"Oodle: stream walk ended at {src}, expected {_srcEnd}." );
	}

	/// <summary>
	/// The decompressed bytes of one block. Threads asking for the same block share one decompression (a map load reads
	/// one pak from many threads at once); the most recently used blocks of all paks stay cached, within CacheBudget.
	/// </summary>
	public byte[] GetBlock( int index )
	{
		Lazy<byte[]> pending;
		lock ( SharedCache )
		{
			for ( var node = SharedCache.First; node != null; node = node.Next )
			{
				if ( node.Value.Reader != this || node.Value.Index != index ) continue;
				SharedCache.Remove( node );
				SharedCache.AddFirst( node );
				return node.Value.Data;
			}
			if ( !_inFlight.TryGetValue( index, out pending ) )
				_inFlight[index] = pending = new Lazy<byte[]>( () => DecompressBlock( index ) );
		}

		byte[] data;
		try
		{
			data = pending.Value;
		}
		finally
		{
			lock ( SharedCache )
			{
				if ( _inFlight.TryGetValue( index, out var current ) && current == pending )
				{
					_inFlight.Remove( index );
					if ( pending.IsValueCreated )
					{
						SharedCache.AddFirst( (this, index, pending.Value) );
						_cachedBytes += pending.Value.Length;
						while ( _cachedBytes > CacheBudget && SharedCache.Count > 1 )
						{
							_cachedBytes -= SharedCache.Last.Value.Data.Length;
							SharedCache.RemoveLast();
						}
					}
				}
			}
		}
		return data;
	}

	private byte[] DecompressBlock( int index )
	{
		var srcStart = _blockSrc[index];
		var srcEnd = index + 1 < _blockSrc.Length ? _blockSrc[index + 1] : _srcEnd;
		var dstLength = Math.Min( _blockSize, _dstLength - (long)index * _blockSize );
		var compressed = _read( srcStart, (int)(srcEnd - srcStart) );
		var memory = OodleDecoder.Decompress( compressed, 0, 0, compressed.Length, dstLength );
		var data = new byte[dstLength];
		Array.Copy( memory, 0, data, 0, dstLength );
		return data;
	}

	/// <summary>Copies decompressed bytes at <paramref name="position"/> into <paramref name="destination"/>.</summary>
	public void Read( long position, Span<byte> destination )
	{
		while ( destination.Length > 0 )
		{
			var index = (int)(position / _blockSize);
			var within = (int)(position % _blockSize);
			var block = GetBlock( index );
			var count = Math.Min( destination.Length, block.Length - within );
			block.AsSpan( within, count ).CopyTo( destination );
			destination = destination[count..];
			position += count;
		}
	}
}
