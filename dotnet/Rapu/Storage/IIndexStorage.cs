namespace Rapu;

/// <summary>
/// Where one index keeps its files. The engine names the files (manifest.json, &lt;segment&gt;.seg and .store,
/// wal-&lt;n&gt;.jsonl, &lt;column&gt;.col, search.json, ...) and reads and writes them only through this: the
/// storage decides where the bytes live. <see cref="FolderStorage"/> (a folder on disk, what
/// <c>RapuEngine.Open(path)</c> uses) and <see cref="MemoryStorage"/> come with the library; implement this to keep an
/// index anywhere else (a database, a blob store, a server over HTTP).
///
/// An index opened for searching only (<see cref="RapuEngine.Options.ReadOnly"/>) calls <see cref="List"/>,
/// <see cref="Exists"/>, <see cref="Version"/> and <see cref="OpenRead"/>; a storage that is only ever searched can
/// throw NotSupportedException from the rest. Calls come from several threads at once.
/// </summary>
public interface IIndexStorage
{
    /// <summary>Where the files are, for messages: a folder path, a URL.</summary>
    string Location { get; }

    /// <summary>The names of the files there, in any order (none when nothing is there yet).</summary>
    IEnumerable<string> List();

    /// <summary>Whether a file of that name is there.</summary>
    bool Exists(string name);

    /// <summary>A number that changes whenever the file is replaced, and 0 when it is missing. search.json is read again when it changes.</summary>
    long Version(string name);

    /// <summary>
    /// Open a file for reading; FileNotFoundException when it is missing. What is opened stays readable until it is
    /// disposed, even when the file is deleted or replaced meanwhile (searches still running on a segment that a
    /// merge replaced read it to the end).
    /// </summary>
    IStorageFile OpenRead(string name);

    /// <summary>A new file. Nothing is seen under `name` until <see cref="IStorageOutput.Commit"/>, which replaces any file of that name at once.</summary>
    IStorageOutput Create(string name);

    /// <summary>A file to append to, created when missing: the write-ahead log. It is read back with <see cref="OpenRead"/> when the index opens.</summary>
    IStorageLog OpenLog(string name);

    /// <summary>
    /// Remove a file; nothing happens when it is missing. Files open for reading stay readable until they are disposed.
    /// It may throw IOException: the engine leaves the file for its next cleanup (when an index opens or closes).
    /// </summary>
    void Delete(string name);

    /// <summary>Taken by the one writer for as long as it writes (an Engine not ReadOnly, an Ingest): IOException when another holds it.</summary>
    IDisposable LockForWriting();
}

/// <summary>A file open for reading. Read is called from many threads at once.</summary>
public interface IStorageFile : IDisposable
{
    /// <summary>The file's size in bytes.</summary>
    long Length { get; }

    /// <summary>Bytes from `offset` on into `buffer`: how many it read, fewer than asked only at the end of the file.</summary>
    int Read(Span<byte> buffer, long offset);

    /// <summary>
    /// The address of the whole file, valid until Dispose (memory-mapped, or held in pinned memory), or 0 when the
    /// storage can't give one. Searches read segments by address: given 0, the engine reads a segment's index file
    /// into memory of its own, and its stored text by <see cref="Read"/>. Called at most a few times per file.
    /// </summary>
    nint Map();
}

/// <summary>A file being written. Nothing is seen until Commit; Dispose without Commit throws it away.</summary>
public interface IStorageOutput : IDisposable
{
    /// <summary>Appends bytes to the end of the file.</summary>
    void Write(ReadOnlySpan<byte> data);

    /// <summary>
    /// Make the file durable and put it in place under its name, replacing any file there, at once: a reader sees the
    /// old file or the new one, never part of one. A crash before this leaves no trace of the file under its name.
    /// </summary>
    void Commit();
}

/// <summary>The write-ahead log: appended to in order, read back with <see cref="IIndexStorage.OpenRead"/> when the index opens.</summary>
public interface IStorageLog : IDisposable
{
    /// <summary>Appends bytes to the end of the log. They need not reach the disk until <see cref="Flush"/>.</summary>
    void Append(ReadOnlySpan<byte> data);

    /// <summary>
    /// Called after each write batch: hand what was appended to the storage, so that the index opened again (or read by
    /// another process) finds it; with `durable` (<see cref="RapuEngine.Options.SyncWal"/>), also wait until it would
    /// survive a power cut.
    /// </summary>
    void Flush(bool durable);
}

/// <summary>
/// Where a <see cref="RapuCatalog"/> keeps its named indexes. Each name has numbered copies (a rebuild writes the next one
/// beside the one being searched), each copy an <see cref="IIndexStorage"/>, and a pointer to the copy in use.
/// <see cref="FolderCatalogStorage"/> (&lt;root&gt;/&lt;name&gt;/g&lt;n&gt;, with a file "current") and
/// <see cref="MemoryCatalogStorage"/> come with the library. A read-only catalog calls Names, Copies, Copy and
/// Current only.
/// </summary>
public interface ICatalogStorage
{
    /// <summary>Where the indexes are, for messages.</summary>
    string Location { get; }

    /// <summary>The names that have anything stored, in any order. The catalog skips names it would not accept (RapuCatalog.ValidName).</summary>
    IEnumerable<string> Names();

    /// <summary>The copies stored for a name, in any order.</summary>
    IEnumerable<int> Copies(string name);

    /// <summary>One copy's files. Asking for a copy needn't make anything: it can come into being when it is first written.</summary>
    IIndexStorage Copy(string name, int copy);

    /// <summary>The copy in use for a name, or 0.</summary>
    int Current(string name);

    /// <summary>Put a copy in use, at once (a crash leaves the old pointer or the new one).</summary>
    void SetCurrent(string name, int copy);

    /// <summary>
    /// Remove one copy, after its engine is closed. Best effort: what can't be removed yet (a file still open
    /// elsewhere) may stay, and is removed again when the catalog next opens.
    /// </summary>
    void Remove(string name, int copy);

    /// <summary>Remove a name: its copies and its pointer. Best effort, like removing a copy.</summary>
    void Remove(string name);

    /// <summary>Taken by the one catalog that writes here: IOException when another holds it.</summary>
    IDisposable LockForWriting();
}
