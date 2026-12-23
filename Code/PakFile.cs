using System;
using ApexMount.Formats;
using ApexMount.Oodle;

namespace ApexMount;

/// <summary>
/// One pak, read through s&amp;box's file system (System.IO.File is not on the whitelist). The streams stay open
/// and reads of each are serialized, because loaders can run on several threads at once. A patch pak also keeps
/// the older paks it's rebuilt from open.
/// </summary>
internal sealed class PakFile : IDisposable
{
	readonly List<(Stream Stream, object Gate)> _streams = [];

	public RPak Pak { get; }

	/// <param name="fileName">The pak's file in <paramref name="directory"/>: a base pak or its newest patch.</param>
	public PakFile( BaseFileSystem fileSystem, string directory, string fileName )
	{
		try
		{
			Pak = new RPak( fileName, Open( fileSystem, $"{directory}/{fileName}" ), n => Open( fileSystem, $"{directory}/{n}" ) );
		}
		catch
		{
			CloseStreams();
			throw;
		}
	}

	ReadBytes Open( BaseFileSystem fileSystem, string path )
	{
		var stream = fileSystem.OpenRead( path );
		var gate = new object();
		lock ( _streams )
			_streams.Add( (stream, gate) );
		return ( position, destination ) =>
		{
			lock ( gate )
			{
				stream.Position = position;
				stream.ReadExactly( destination );
			}
		};
	}

	void CloseStreams()
	{
		lock ( _streams )
		{
			foreach ( var (stream, gate) in _streams )
				lock ( gate )
					stream.Dispose();
			_streams.Clear();
		}
	}

	public void Dispose()
	{
		Pak?.ReleaseCache();
		CloseStreams();
	}
}
