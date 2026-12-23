using System.IO.MemoryMappedFiles;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace Rapu;

/// <summary>
/// An index in a folder on disk, one file per name: the default storage (<c>RapuEngine.Open(path)</c>). Created when
/// first written. Segment files are memory-mapped, so opening an index reads little, RAM holds only the parts
/// searches touch, and under memory pressure the OS drops those pages (the file has them) instead of writing them
/// to the page file. DOCSEARCH_NOMMAP=1 reads segments into memory instead (for A/B runs). New files are written as
/// &lt;name&gt;.tmp and renamed into place; the writer holds write.lock open while it writes.
/// </summary>
public sealed class FolderStorage : IIndexStorage
{
    /// <summary>The default for <see cref="MemoryMap"/> (DOCSEARCH_NOMMAP=1 in the command-line tool: off).</summary>
    internal static readonly bool MapFilesDefault = Tuning.Get("DOCSEARCH_NOMMAP") != "1";

    /// <summary>An index in the folder <paramref name="path"/>, created when first written.</summary>
    public FolderStorage(string path) : this(path, MapFilesDefault) { }

    /// <summary>
    /// An index in the folder <paramref name="path"/>. <paramref name="memoryMap"/>: read segment files through memory
    /// maps (the default, and the fastest). Turn it off for file systems that map badly, such as some network drives
    /// and container volumes; reads then go through the file instead.
    /// </summary>
    public FolderStorage(string path, bool memoryMap)
    {
        Path = System.IO.Path.GetFullPath(path);
        MemoryMap = memoryMap;
    }

    /// <summary>Whether segment files are read through memory maps.</summary>
    public bool MemoryMap { get; }

    /// <summary>The folder (full path).</summary>
    public string Path { get; }

    /// <inheritdoc/>
    public string Location => Path;

    string At(string name) => System.IO.Path.Combine(Path, name);

    /// <inheritdoc/>
    public IEnumerable<string> List() =>
        Directory.Exists(Path) ? Directory.EnumerateFiles(Path).Select(f => System.IO.Path.GetFileName(f)) : [];

    /// <inheritdoc/>
    public bool Exists(string name) => File.Exists(At(name));

    /// <inheritdoc/>
    public long Version(string name)
    {
        var f = new FileInfo(At(name));
        return f.Exists ? f.LastWriteTimeUtc.Ticks : 0;
    }

    /// <inheritdoc/>
    public IStorageFile OpenRead(string name)
    {
        try
        {
            return new FolderFile(At(name), FileOptions.RandomAccess, MemoryMap);
        }
        catch (DirectoryNotFoundException e)
        {
            throw new FileNotFoundException($"{At(name)}: no such file (the folder is missing)", At(name), e);
        }
    }

    /// <summary>Any file on disk, for reading (Builder's input).</summary>
    internal static IStorageFile OpenFile(string path) => new FolderFile(path, FileOptions.None, MapFilesDefault);

    /// <inheritdoc/>
    public IStorageOutput Create(string name)
    {
        Directory.CreateDirectory(Path);
        return new FolderOutput(At(name));
    }

    /// <inheritdoc/>
    public IStorageLog OpenLog(string name)
    {
        Directory.CreateDirectory(Path);
        return new FolderLog(At(name));
    }

    /// <inheritdoc/>
    public void Delete(string name)
    {
        try
        {
            File.Delete(At(name));
        }
        catch (DirectoryNotFoundException)
        {
        }
    }

    /// <inheritdoc/>
    public IDisposable LockForWriting()
    {
        Directory.CreateDirectory(Path);
        return WriteLock.Take(Path);
    }

    /// <inheritdoc/>
    public override string ToString() => Path;

    internal bool FolderExists => Directory.Exists(Path);

    /// <summary>The folder and all in it (an Ingest abandoned in a folder it made).</summary>
    internal void RemoveFolder()
    {
        try
        {
            Directory.Delete(Path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    sealed unsafe class FolderFile : IStorageFile
    {
        readonly SafeFileHandle handle;
        readonly Lock gate = new();
        MemoryMappedFile? map;
        MemoryMappedViewAccessor? view;
        byte* ptr;

        readonly bool mapFiles;

        public FolderFile(string path, FileOptions options, bool mapFiles)
        {
            this.mapFiles = mapFiles;
            // FileShare.Delete: a file merged away or replaced may be deleted while searches still read it.
            // RandomAccess (segments): no 64-128 KB read-ahead on random page faults and range reads.
            handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, options);
            Io.Hint(handle);
            Length = RandomAccess.GetLength(handle);
        }

        public long Length { get; }

        public int Read(Span<byte> buffer, long offset) => RandomAccess.Read(handle, buffer, offset);

        public nint Map()
        {
            if (!mapFiles || Length == 0) return 0;
            lock (gate)
            {
                ObjectDisposedException.ThrowIf(handle.IsClosed, this);
                if (view == null)
                {
                    map = MemoryMappedFile.CreateFromFile(handle, null, 0, MemoryMappedFileAccess.Read, HandleInheritability.None, leaveOpen: true);
                    view = map.CreateViewAccessor(0, Length, MemoryMappedFileAccess.Read);
                    byte* p = null;
                    view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                    ptr = p + view.PointerOffset;
                }
                return (nint)ptr;
            }
        }

        public void Dispose()
        {
            lock (gate)
            {
                if (view != null)
                {
                    view.SafeMemoryMappedViewHandle.ReleasePointer();
                    view.Dispose();
                    map!.Dispose();
                    view = null;
                    ptr = null;
                }
                handle.Dispose();
            }
        }
    }

    sealed class FolderOutput : IStorageOutput
    {
        readonly string path;
        readonly FileStream fs;
        bool done;

        public FolderOutput(string path)
        {
            this.path = path;
            // 64 KB: small writes go out in batches; large ones go straight to the file. (Under the large object heap's 85,000 bytes.)
            fs = new FileStream(path + ".tmp", FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16);
            Io.Hint(fs.SafeFileHandle);
        }

        public void Write(ReadOnlySpan<byte> data) => fs.Write(data);

        public void Commit()
        {
            ObjectDisposedException.ThrowIf(done, this);
            fs.Flush(true);
            fs.Dispose();
            done = true;
            File.Move(path + ".tmp", path, true);
        }

        public void Dispose()
        {
            if (done) return;
            done = true;
            fs.Dispose();
            try
            {
                File.Delete(path + ".tmp");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    sealed class FolderLog(string path) : IStorageLog
    {
        // Others may read it (a read-only tool replays the WAL of an index a server is writing), none may write.
        readonly FileStream fs = new(path, FileMode.Append, FileAccess.Write, FileShare.Read);

        public void Append(ReadOnlySpan<byte> data) => fs.Write(data);

        public void Flush(bool durable) => fs.Flush(durable);

        public void Dispose() => fs.Dispose();
    }
}

/// <summary>
/// Named indexes in a folder: &lt;root&gt;/&lt;name&gt;/g&lt;n&gt; for each copy (an index folder), and
/// &lt;root&gt;/&lt;name&gt;/current naming the copy in use. The default storage of <c>RapuCatalog.Open(path)</c>.
/// </summary>
public sealed partial class FolderCatalogStorage : ICatalogStorage
{
    /// <summary>Named indexes under the folder <paramref name="root"/>, created when first written.</summary>
    public FolderCatalogStorage(string root) : this(root, FolderStorage.MapFilesDefault) { }

    /// <summary>Named indexes under the folder <paramref name="root"/>; <paramref name="memoryMap"/> as in <see cref="FolderStorage(string, bool)"/>.</summary>
    public FolderCatalogStorage(string root, bool memoryMap)
    {
        Root = Path.GetFullPath(root);
        MemoryMap = memoryMap;
    }

    /// <summary>Whether the indexes read segment files through memory maps.</summary>
    public bool MemoryMap { get; }

    /// <summary>The folder (full path).</summary>
    public string Root { get; }

    /// <inheritdoc/>
    public string Location => Root;

    [GeneratedRegex(@"^g(\d+)$")]
    private static partial Regex GenRe();

    string Dir(string name) => Path.Combine(Root, name);

    /// <inheritdoc/>
    public IEnumerable<string> Names() =>
        Directory.Exists(Root) ? Directory.EnumerateDirectories(Root).Select(d => Path.GetFileName(d)) : [];

    /// <inheritdoc/>
    public IEnumerable<int> Copies(string name)
    {
        if (!Directory.Exists(Dir(name))) yield break;
        foreach (string d in Directory.EnumerateDirectories(Dir(name)))
            if (GenRe().Match(Path.GetFileName(d)) is { Success: true } m && int.TryParse(m.Groups[1].Value, out int g))
                yield return g;
    }

    /// <inheritdoc/>
    public IIndexStorage Copy(string name, int copy) => new FolderStorage(Path.Combine(Root, name, "g" + copy), MemoryMap);

    /// <inheritdoc/>
    public int Current(string name)
    {
        string path = Path.Combine(Dir(name), "current");
        if (!File.Exists(path)) return 0;
        var m = GenRe().Match(File.ReadAllText(path).Trim());
        return m.Success && int.TryParse(m.Groups[1].Value, out int g) ? g : 0;
    }

    /// <inheritdoc/>
    public void SetCurrent(string name, int copy)
    {
        Directory.CreateDirectory(Dir(name));
        string path = Path.Combine(Dir(name), "current");
        File.WriteAllText(path + ".tmp", "g" + copy);
        File.Move(path + ".tmp", path, true);
    }

    /// <inheritdoc/>
    public void Remove(string name, int copy) => TryRemove(Path.Combine(Root, name, "g" + copy));

    /// <inheritdoc/>
    public void Remove(string name) => TryRemove(Dir(name));

    /// <inheritdoc/>
    public IDisposable LockForWriting()
    {
        Directory.CreateDirectory(Root);
        return WriteLock.Take(Root);
    }

    /// <inheritdoc/>
    public override string ToString() => Root;

    static void TryRemove(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}

/// <summary>
/// The writer's hold on a folder: a file, write.lock, kept open for as long as the folder is being written.
/// A second writer (another process, or this one by mistake) fails to open it, so two can never write one index.
/// Searching a folder read-only takes no lock.
/// </summary>
sealed class WriteLock : IDisposable
{
    public const string FileName = "write.lock";
    readonly FileStream file;

    WriteLock(FileStream file) => this.file = file;

    /// <summary>Throws IOException when the folder is already being written.</summary>
    public static WriteLock Take(string dir)
    {
        string path = Path.Combine(dir, FileName);
        FileStream fs;
        try
        {
            // Others may read it (it names the holder), none may write: the second writer stops here.
            fs = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 64, FileOptions.DeleteOnClose);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"{dir} is already open for writing (by this or another process). Open it with ReadOnly to search it only.", e);
        }
        fs.SetLength(0);
        fs.Write(System.Text.Encoding.UTF8.GetBytes($"pid {Environment.ProcessId} since {DateTime.UtcNow:O}\n"));
        fs.Flush();
        return new WriteLock(fs);
    }

    public void Dispose() => file.Dispose();
}
