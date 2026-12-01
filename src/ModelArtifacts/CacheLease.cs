namespace ModelArtifacts;

// A held OS file lock, not a durable marker claiming that some owner is still alive.
// Process exit closes the handle; a future cache cleanup can then reclaim the marker.
internal sealed class CacheLease(FileStream stream, string path, Action<CacheLease> released) : IDisposable
{
    private FileStream? handle = stream;

    public void Dispose()
    {
        var owned = Interlocked.Exchange(ref handle, null);
        if (owned is null) return;
        try { owned.Dispose(); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        try { File.Delete(path); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        released(this);
    }
}
