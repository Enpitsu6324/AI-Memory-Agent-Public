using AIMemoryAgent.Collector.OpenAI.Local;
using AIMemoryAgent.RawArchive;

if (args.Length != 5
    || !Enum.TryParse<CommitBoundary>(args[0], ignoreCase: true, out var boundary)
    || !int.TryParse(args[4], out var chunkBytes))
{
    return 2;
}

var observer = new PauseAtBoundaryObserver(boundary, args[3]);
var descriptor = new OpenAiRawCollector(args[2], chunkBytes).CreateDescriptor(args[1]);
descriptor = descriptor with { OriginalPath = args[1], CanonicalPath = Path.GetFullPath(args[1]) };
new DurableRawCollector(args[2], chunkBytes, observer).CollectFile(descriptor);
return 0;

file sealed class PauseAtBoundaryObserver(CommitBoundary target, string signalPath) : ICommitBoundaryObserver
{
    public void OnBoundary(CommitBoundary boundary, RawCommitTransaction transaction)
    {
        if (boundary != target)
        {
            return;
        }

        File.WriteAllText(signalPath, boundary.ToString());
        using (var signal = new FileStream(signalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            signal.Flush(flushToDisk: true);
        }

        Thread.Sleep(Timeout.Infinite);
    }
}
