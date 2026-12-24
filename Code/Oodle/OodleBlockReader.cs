using System;
using System.Collections.Generic;
using System.IO;

namespace ApexMount.Oodle;

/// <summary>
/// Random access to an Oodle stream made of independently compressed blocks (Apex compresses its paks in 16 MiB blocks).
/// A block is a run of 256 KiB pieces, each needing only what's before it in the block, so a block is decoded as far as
/// something was read from it and no further. Where the pieces are in the compressed data is found by walking their headers,
/// without decoding anything.
/// </summary>
public sealed class OodleBlockReader
{
	/// <summary>The size of the blocks Apex compresses its paks in.</summary>
	public const int DefaultBlockSize = 0x1000000;

	private const int PieceSize = OodleDecoder.PieceSize;

	private readonly ReadBytes _read;
	private readonly long _dstLength;
	private readonly int _blockSize;
	/// <summary>Where each piece starts in the compressed file, and at the end where the last one ends.</summary>
	private readonly long[] _pieces;
	/// <summary>The blocks in <see cref="SharedCache"/>, by index.</summary>
	private readonly Block[] _blocks;

	/// <summary>
	/// A block and how much of it is decompressed. The bytes before <see cref="Ready"/> don't change any more, so they're read
	/// without a lock while another thread decodes the next ones.
	/// </summary>
	private sealed class Block( OodleBlockReader reader, int index, int length )
	{
		public readonly OodleBlockReader Reader = reader;
		public readonly int Index = index, Length = length;
		/// <summary>The block's bytes, then the room the decoder works in (see <see cref="OodleDecoder.BufferSize"/>).</summary>
		public byte[] Data;
		public volatile int Ready;
		/// <summary>How many reads are using it. Guarded by <see cref="SharedCache"/>'s lock.</summary>
		public int Users;
	}

	// The blocks of every open pak share one budget, most recently used first, instead of each pak keeping its own: a map
	// load opens a dozen paks, and per-pak caches of 16 MiB blocks added up to gigabytes that stayed resident.
	private static readonly LinkedList<Block> SharedCache = new();
	/// <summary>Buffers of blocks that left the cache, for the next ones. Only whole blocks': they're all one size.</summary>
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
			foreach ( var block in _blocks )
			{
				if ( block is null )
					continue;
				SharedCache.Remove( block );
				Forget( block );
			}
		}
	}

	/// <summary>Frees every cached block and the buffers kept for reuse. Call when a big load is done.</summary>
	public static void ReleaseAll()
	{
		lock ( SharedCache )
		{
			foreach ( var block in SharedCache )
				Forget( block );
			SharedCache.Clear();
			Spare.Clear();
		}
	}

	/// <summary>Takes a block out of its reader and the budget; a read still using it keeps it until it's done.</summary>
	private static void Forget( Block block )
	{
		_cachedBytes -= block.Length;
		block.Reader._blocks[block.Index] = null;
	}

	/// <param name="read">Reads the compressed file at an absolute position.</param>
	public OodleBlockReader( ReadBytes read, long srcOffset, long srcLength, long dstLength, int blockSize = DefaultBlockSize )
	{
		_read = read;
		_dstLength = dstLength;
		_blockSize = blockSize;
		var srcEnd = srcOffset + srcLength;

		_blocks = new Block[(int)((dstLength + blockSize - 1) / blockSize)];
		_pieces = new long[(dstLength + PieceSize - 1) / PieceSize + 1];

		// Walk the stream: each piece has a 2 byte stream header, then a quantum header giving its compressed size.
		var src = srcOffset;
		Span<byte> hdr = stackalloc byte[8];
		for ( var i = 0; i < _pieces.Length - 1; i++ )
		{
			_pieces[i] = src;
			read( src, hdr );
			if ( (hdr[0] & 0xF) != 0xC )
				throw new InvalidDataException( $"Oodle: bad stream header at {src}." );
			var uncompressed = ((hdr[0] >> 6) & 1) != 0;
			var useChecksums = (hdr[1] >> 7) != 0;
			src += 2;

			if ( uncompressed )
			{
				src += Math.Min( PieceSize, dstLength - (long)i * PieceSize );
				continue;
			}
			var v = (uint)((hdr[2] << 16) | (hdr[3] << 8) | hdr[4]);
			var size = v & 0x3FFFF;
			if ( size != 0x3ffff )
				src += (useChecksums ? 6 : 3) + size + 1;
			else if ( (v >> 18) == 1 )
				src += 4; // memset quantum
			else
				throw new InvalidDataException( $"Oodle: unsupported quantum header at {src}." );
		}
		_pieces[^1] = src;
		if ( src != srcEnd )
			throw new InvalidDataException( $"Oodle: stream walk ended at {src}, expected {srcEnd}." );
	}

	/// <summary>One block, to give back with <see cref="Release"/>. The most recently used ones of all paks stay cached.</summary>
	private Block Acquire( int index )
	{
		lock ( SharedCache )
		{
			var block = _blocks[index];
			if ( block is null )
			{
				block = _blocks[index] = new Block( this, index, (int)Math.Min( _blockSize, _dstLength - (long)index * _blockSize ) );
				_cachedBytes += block.Length;
			}
			else
			{
				SharedCache.Remove( block );
			}
			SharedCache.AddFirst( block );
			block.Users++;
			Trim();
			return block;
		}
	}

	private static void Release( Block block )
	{
		lock ( SharedCache )
			block.Users--;
	}

	/// <summary>Lets the least recently used blocks go until the rest fit the budget, except those being read.</summary>
	private static void Trim()
	{
		for ( var node = SharedCache.Last; node is not null && _cachedBytes > CacheBudget; )
		{
			var (block, previous) = (node.Value, node.Previous);
			if ( block.Users == 0 )
			{
				SharedCache.Remove( node );
				Forget( block );
				if ( block.Data is not null && block.Length == DefaultBlockSize )
					Spare.Push( block.Data );
			}
			node = previous;
		}
	}

	/// <summary>
	/// Decompresses a block up to <paramref name="end"/>. The lock is only held for a piece at a time: threads that need less
	/// of the block than this one don't wait for all of it.
	/// </summary>
	private void Decompress( Block block, int end )
	{
		while ( block.Ready < end )
		{
			lock ( block )
			{
				var ready = block.Ready;
				if ( ready >= end )
					return;
				block.Data ??= TakeBuffer( block.Length );
				// The decoder may look a little past the piece's end, so it's told where the block ends too.
				var piece = (int)(((long)block.Index * _blockSize + ready) / PieceSize);
				var last = Math.Min( _pieces.Length - 1, piece + (block.Length - ready + PieceSize - 1) / PieceSize );
				using ( LoadStats.Measure( "block decompress (256 KB)" ) )
					block.Ready = ready + OodleDecoder.DecompressPiece( _read, _pieces[piece], _pieces[piece + 1], _pieces[last], block.Data, block.Length, ready );
			}
		}
	}

	private static byte[] TakeBuffer( int length )
	{
		if ( length == DefaultBlockSize )
			lock ( SharedCache )
				if ( Spare.TryPop( out var spare ) )
					return spare;
		return new byte[OodleDecoder.BufferSize( length )];
	}

	/// <summary>Copies decompressed bytes at <paramref name="position"/> into <paramref name="destination"/>. Thread-safe.</summary>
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
				count = Math.Min( destination.Length, block.Length - within );
				Decompress( block, within + count );
				block.Data.AsSpan( within, count ).CopyTo( destination );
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
