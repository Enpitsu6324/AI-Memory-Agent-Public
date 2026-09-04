using AIMemoryAgent.Extraction;
using AIMemoryAgent.MemoryCore;

if (args.Length != 3 || !Enum.TryParse<MemoryCommitBoundary>(args[0], true, out var boundary))
{
    return 2;
}

var repository = new FileMemoryRepository(args[1], new PauseObserver(boundary, args[2]));
var engine = new MemoryEngine(repository);
var memory = repository.LoadAll().Single();
engine.ApplyManualOverride(memory.MemoryId, "人工修订后的内容", MemoryStatus.Active, DateTime.UnixEpoch);
return 0;

file sealed class PauseObserver(MemoryCommitBoundary target, string signal) : IMemoryCommitObserver
{
    public void OnBoundary(MemoryCommitBoundary boundary)
    {
        if (boundary != target) return;
        File.WriteAllText(signal, boundary.ToString());
        using (var stream = new FileStream(signal, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            stream.Flush(true);
        }

        Thread.Sleep(Timeout.Infinite);
    }
}
