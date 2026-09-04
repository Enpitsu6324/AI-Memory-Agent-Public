namespace AIMemoryAgent.Canonical;

public static class CanonicalCorpusLock
{
    private const string FileName = ".canonical-access-v1.lock";

    public static IDisposable AcquireRead(string canonicalRoot, TimeSpan? timeout = null) =>
        Acquire(canonicalRoot, FileAccess.Read, FileShare.Read, timeout ?? TimeSpan.FromSeconds(30));

    public static IDisposable AcquireWrite(string canonicalRoot, TimeSpan? timeout = null) =>
        Acquire(canonicalRoot, FileAccess.ReadWrite, FileShare.None, timeout ?? TimeSpan.FromSeconds(30));

    private static FileStream Acquire(string canonicalRoot, FileAccess access, FileShare share, TimeSpan timeout)
    {
        var root = Path.GetFullPath(canonicalRoot);
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, FileName);
        var started = DateTime.UtcNow;
        while (true)
        {
            try { return new FileStream(path, FileMode.OpenOrCreate, access, share, 1, FileOptions.WriteThrough); }
            catch (IOException) when (DateTime.UtcNow - started < timeout) { Thread.Sleep(25); }
        }
    }
}