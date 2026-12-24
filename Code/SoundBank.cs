using System;
using ApexMount.Formats;

namespace ApexMount;

/// <summary>
/// Apex's sounds: their names, and reading the data of one. Only the bank's header is kept. The names of the voices, by far the
/// most sounds, are read when one is first looked up.
/// </summary>
internal sealed class SoundBank : IDisposable
{
	const string Directory = "audio/ship";
	const string BankPath = $"{Directory}/general.mbnk";
	const string StreamPrefix = "general_";

	readonly Stream _bankStream;
	readonly object _bankGate = new();
	readonly MilesBank _bank;

	/// <summary>The installed .mstr files, by their number in the bank. Null for those that aren't.</summary>
	readonly MilesStreamFile[] _files;

	/// <summary>The installed languages by name ("english"), as their files are called.</summary>
	readonly Dictionary<string, int> _languages = new( StringComparer.OrdinalIgnoreCase );

	readonly Lazy<Names> _names;

	/// <summary>The language of voices unless another is asked for: the first one installed.</summary>
	public int DefaultLanguage { get; }

	/// <summary>The bank of the game. Null when the install has none.</summary>
	public static SoundBank Open( GameMount mount ) => mount.OpenGameFile( BankPath ) is { } stream ? new SoundBank( mount, stream ) : null;

	SoundBank( GameMount mount, Stream stream )
	{
		_bankStream = stream;
		_names = new Lazy<Names>( () => new Names( _bank ) );
		try
		{
			_bank = new MilesBank( ReadBank, stream.Length );
			_files = new MilesStreamFile[_bank.Streams.Count];
			foreach ( var path in mount.FindGameFiles( Directory, "*.mstr" ) )
				OpenStreamFile( mount, Path.GetFileName( path ) );
			DefaultLanguage = _languages.Count > 0 ? _languages.Values.Min() : 0;
		}
		catch
		{
			Dispose();
			throw;
		}
	}

	void OpenStreamFile( GameMount mount, string fileName )
	{
		var stream = mount.OpenGameFile( $"{Directory}/{fileName}" );
		if ( stream is null )
			return;
		MilesStreamFile file;
		try
		{
			file = new MilesStreamFile( stream );
		}
		catch ( Exception e ) when ( e.IsUnreadable() )
		{
			stream.Dispose();
			return;
		}

		var number = 0;
		while ( number < _files.Length && (_bank.Streams[number] != file.Id || _files[number] is not null) )
			number++;
		if ( number == _files.Length )
		{
			// Left from another version of the game.
			file.Dispose();
			return;
		}
		_files[number] = file;

		// "general_english.mstr" and "general_english_patch_1.mstr".
		var language = number % (1 + _bank.Languages) - 1;
		if ( language >= 0 && fileName.StartsWith( StreamPrefix ) )
			_languages[Path.GetFileNameWithoutExtension( fileName )[StreamPrefix.Length..].Split( '_' )[0]] = language;
	}

	void ReadBank( long position, Span<byte> destination )
	{
		lock ( _bankGate )
		{
			_bankStream.Position = position;
			_bankStream.ReadExactly( destination );
		}
	}

	/// <summary>The names of the sounds without a language, by number: effects and music, and some voices.</summary>
	public string[] ReadCommonNames() => _bank.ReadNames( 0, _bank.CommonCount );

	/// <summary>Whether an installed language is called this.</summary>
	public bool TryFindLanguage( string name, out int language ) => _languages.TryGetValue( name, out language );

	/// <summary>Finds a sound by name, whatever its case. -1 when there is none.</summary>
	public int Find( string name ) => _names.Value.Find( name );

	/// <summary>Reads a sound's data, for <see cref="RadAudio.RadAudioDecoder"/>.</summary>
	public byte[] ReadSound( int sound, int language )
	{
		var place = _bank.ReadSound( sound, language );
		if ( place.Stream >= _files.Length || _files[place.Stream] is not { } file )
			throw new FileNotFoundException( "The file with the sound's data isn't installed." );
		return file.ReadSound( place );
	}

	public void Dispose()
	{
		lock ( _bankGate )
			_bankStream.Dispose();
		foreach ( var file in _files ?? [] )
			file?.Dispose();
	}

	/// <summary>Finds sounds by name through a hash of each, as the names themselves would take some 30 MB.</summary>
	sealed class Names
	{
		readonly MilesBank _bank;
		readonly ulong[] _hashes;
		readonly int[] _sounds;

		public Names( MilesBank bank )
		{
			_bank = bank;
			_hashes = new ulong[bank.Count];
			_sounds = new int[bank.Count];
			const int step = 1 << 16;
			for ( var first = 0; first < bank.Count; first += step )
			{
				var names = bank.ReadNames( first, Math.Min( step, bank.Count - first ) );
				for ( var i = 0; i < names.Length; i++ )
				{
					_hashes[first + i] = Hash( names[i] );
					_sounds[first + i] = first + i;
				}
			}
			Array.Sort( _hashes, _sounds );
		}

		public int Find( string name )
		{
			var hash = Hash( name );
			var index = Array.BinarySearch( _hashes, hash );
			if ( index < 0 )
				return -1;
			while ( index > 0 && _hashes[index - 1] == hash )
				index--;
			for ( ; index < _hashes.Length && _hashes[index] == hash; index++ )
				if ( string.Equals( _bank.ReadNames( _sounds[index], 1 )[0], name, StringComparison.OrdinalIgnoreCase ) )
					return _sounds[index];
			return -1;
		}

		/// <summary>FNV-1a of the lower case name.</summary>
		static ulong Hash( string name )
		{
			var hash = 14695981039346656037ul;
			foreach ( var c in name )
				hash = (hash ^ char.ToLowerInvariant( c )) * 1099511628211ul;
			return hash;
		}
	}
}
