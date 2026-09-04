using AIMemoryAgent.Canonical;

if (args.Length != 3 || !Enum.TryParse<CanonicalCommitBoundary>(args[0], true, out var boundary))
{
    return 2;
}

new CanonicalWriter(args[1], new PauseObserver(boundary, args[2]))
    .WriteConversation(Fixture("new-after-crash"), "rawsnap_test");
return 0;

static CanonicalConversation Fixture(string body)
{
    var id = "openai-local:crash-thread";
    var when = DateTime.UnixEpoch;
    var message = new CanonicalMessage(
        "msg_crash", id, 1, "assistant", when, when, "raw:1:0", "sha256:test",
        "assistant-visible", "openai-local-v1", 1, 0, 10, ["rawref:openai-local-v1:test:g1:0-10"], body);
    return new CanonicalConversation(id, "openai-local-work", "crash-thread", when, when, "none",
        "local-unknown", "complete", [message], []);
}

file sealed class PauseObserver(CanonicalCommitBoundary target, string signal) : ICanonicalCommitObserver
{
    public void OnBoundary(CanonicalCommitBoundary boundary, string conversationId)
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
