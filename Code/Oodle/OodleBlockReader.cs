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
	/// <summary>The size of the blocks Apex compresses its paks in.</summary>
	public const int DefaultBlockSize = 0x1000000;

	private readonly ReadBytes _read;
	private readonly long _dstLength;
	private readonly int _blockSize;
	private readonly long[] _blockSrc;
	private readonly long _srcEnd;
	private readonly Dictionary<int, Block> _inFlight = new();

	/// <summary>
	/// A decompressed block. Once it has left the cache and nobody is copying from it, its buffer is used for the next one.
	/// </summary>
	private sealed class Block( OodleBlockReader reader, int index )
	{
		public readonly OodleBlockReader Reader = reader;
		public readonly int Index = index;
		public readonly Lazy<byte[]> Data = new( () => reader.DecompressBlock( index ) );
		public int Users;
		public bool Cached;
	}

	// Decompressed blocks of every open pak share one budget, most recently used first, instead of each pak keeping its
	// own: a map load opens a dozen paks, and per-pak caches of 16 MiB blocks added up to gigabytes that stayed resident.
	private static readonly LinkedList<Block> SharedCache = new();
	private static readonly Stack<byte[]> Spare = new();
	private static long _cachedBytes;
	/// <summary>The shared budget for decompressed blocks, in bytes (24 blocks of 16 MiB).</summary>
	public static long CacheBudget { get; set; } = 24L * DefaultBlockSize;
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
					_cachedBytes -= node.Value.Data.Value.Length;
					node.Value.Cached = false;
					SharedCache.Remove( node );
				}
				node = next;
			}
		}
	}

	/// <summary>Frees every cached block and the buffers kept for reuse. Call when a big load is done.</summary>
	public static void ReleaseAll()
	{
		lock ( SharedCache )
		{
			foreach ( var block in SharedCache )
				block.Cached = false;
			SharedCache.Clear();
			_cachedBytes = 0;
			Spare.Clear();
		}
	}

	/// <param name="read">Reads the compressed file at an absolute position.</param>
	public OodleBlockReader( ReadBytes read, long srcOffset, long srcLength, long dstLength, int blockSize = DefaultBlockSize )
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
		var hdr = new byte[6];
		while ( dst < dstLength )
		{
			if ( dst % blockSize == 0 )
				_blockSrc[dst / blockSize] = src;

			read( src, hdr );
			if ( (dst & 0x3FFFF) == 0 )
			{
				if ( (hdr[0] & 0xF) != 0xC )
					throw new InvalidDataException( $"Oodle: bad stream header at {src}." );
				uncompressed = ((hdr[0] >> 6) & 1) != 0;
				useChecksums = (hdr[1] >> 7) != 0;
				src += 2;
				read( src, hdr );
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
	/// One block, decompressed, to give back with <see cref="Release"/>. Threads asking for the same block share one
	/// decompression (a map load reads one pak from many threads at once); the most recently used blocks of all paks stay
	/// cached, within CacheBudget.
	/// </summary>
	private Block Acquire( int index )
	{
		Block block;
		lock ( SharedCache )
		{
			for ( var node = SharedCache.First; node != null; node = node.Next )
			{
				if ( node.Value.Reader != this || node.Value.Index != index ) continue;
				SharedCache.Remove( node );
				SharedCache.AddFirst( node );
				node.Value.Users++;
				return node.Value;
			}
			if ( !_inFlight.TryGetValue( index, out block ) )
				_inFlight[index] = block = new Block( this, index );
			block.Users++;
		}

		var read = false;
		try
		{
			_ = block.Data.Value;
			read = true;
			return block;
		}
		finally
		{
			lock ( SharedCache )
			{
				if ( _inFlight.TryGetValue( index, out var current ) && current == block )
				{
					_inFlight.Remove( index );
					if ( read )
					{
						block.Cached = true;
						SharedCache.AddFirst( block );
						_cachedBytes += block.Data.Value.Length;
						while ( _cachedBytes > CacheBudget && SharedCache.Count > 1 )
						{
							var last = SharedCache.Last.Value;
							SharedCache.RemoveLast();
							_cachedBytes -= last.Data.Value.Length;
							last.Cached = false;
							Recycle( last );
						}
					}
				}
			}
		}
	}

	private static void Release( Block block )
	{
		lock ( SharedCache )
		{
			block.Users--;
			Recycle( block );
		}
	}

	/// <summary>Keeps a block's buffer for the next one if nothing uses it any more. Only whole blocks: they're all one size.</summary>
	private static void Recycle( Block block )
	{
		if ( block.Users == 0 && !block.Cached && block.Data.Value.Length == DefaultBlockSize )
			Spare.Push( block.Data.Value );
	}

	private byte[] DecompressBlock( int index )
	{
		var srcStart = _blockSrc[index];
		var srcEnd = index + 1 < _blockSrc.Length ? _blockSrc[index + 1] : _srcEnd;
		var dstLength = (int)Math.Min( _blockSize, _dstLength - (long)index * _blockSize );
		byte[] data = null;
		if ( dstLength == DefaultBlockSize )
			lock ( SharedCache )
				Spare.TryPop( out data );
		data ??= new byte[dstLength];
		using ( LoadStats.Measure( "block decompress" ) )
			OodleDecoder.Decompress( _read, srcStart, (int)(srcEnd - srcStart), data );
		return data;
	}

	/// <summary>Copies decompressed bytes at <paramref name="position"/> into <paramref name="destination"/>.</summary>
	public void Read( long position, Span<byte> destination )
	{
		while ( destination.Length > 0 )
		{
			var index = (int)(position / _blockSize);
			var within = (int)(position % _blockSize);
			var block = Acquire( index );
			int count;
			try
			{
				var data = block.Data.Value;
				count = Math.Min( destination.Length, data.Length - within );
				data.AsSpan( within, count ).CopyTo( destination );
			}
			finally
			{
				Release( block );
			}
			destination = destination[count..];
			position += count;
		}
	}
}
