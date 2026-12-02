using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIMemoryAgent.Canonical;

public sealed class CanonicalWriter
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly string _root;
    private readonly ICanonicalCommitObserver _observer;
    private readonly string? _controlRoot;

    public CanonicalWriter(string canonicalRoot, ICanonicalCommitObserver? observer = null, string? controlRoot = null)
    {
        _root = Path.GetFullPath(canonicalRoot);
        _observer = observer ?? NoOpCanonicalCommitObserver.Instance;
        _controlRoot = controlRoot;
    }

    public void Recover()
    {
        using var corpusLock = CanonicalCorpusLock.AcquireWrite(_root);
        RecoverCore();
    }

    private void RecoverCore()
    {
        var transactions = Path.Combine(_root, ".transactions");
        if (!Directory.Exists(transactions)) return;
        foreach (var path in Directory.EnumerateFiles(transactions, "*.json"))
        {
            var transaction = JsonSerializer.Deserialize<SwapTransaction>(File.ReadAllText(path))
                ?? throw new InvalidDataException("Canonical transaction is invalid.");
            if (Directory.Exists(transaction.Target))
            {
                DeleteDirectory(transaction.Stage);
                DeleteDirectory(transaction.Backup);
            }
            else if (Directory.Exists(transaction.Stage))
            {
                Directory.Move(transaction.Stage, transaction.Target);
                DeleteDirectory(transaction.Backup);
            }
            else if (Directory.Exists(transaction.Backup))
            {
                Directory.Move(transaction.Backup, transaction.Target);
            }

            MarkChanged();
            File.Delete(path);
        }
    }

    public void WriteAll(IEnumerable<CanonicalConversation> conversations, string rawSnapshotId,
        Action<int, int>? progress = null, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        using var corpusLock = CanonicalCorpusLock.AcquireWrite(_root);
        RecoverCore();
        var ordered = conversations.OrderBy(item => item.ConversationId, StringComparer.Ordinal).ToArray();
        progress?.Invoke(0, ordered.Length);
        for (var index = 0; index < ordered.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            WriteConversationCore(ordered[index], rawSnapshotId);
            progress?.Invoke(index + 1, ordered.Length);
        }
    }

    public void WriteConversation(CanonicalConversation conversation, string rawSnapshotId)
    {
        using var corpusLock = CanonicalCorpusLock.AcquireWrite(_root);
        RecoverCore();
        WriteConversationCore(conversation, rawSnapshotId);
    }

    private void WriteConversationCore(CanonicalConversation conversation, string rawSnapshotId)
    {
        var folder = "conv_" + HashText(conversation.ConversationId)[..24];
        var target = Path.Combine(_root, "conversations", folder);
        var files = RenderFiles(conversation);
        if (Directory.Exists(target))
        {
            var integrity = new CanonicalIntegrityVerifier().VerifyConversation(target);
            if (!integrity.Passed)
            {
                throw new InvalidDataException("Existing Canonical conversation was modified or corrupted; automatic overwrite refused.");
            }

            var manifest = File.ReadAllBytes(Path.Combine(target, "integrity.manifest"));
            const string snapshotPrefix = "Raw-Snapshot-ID: ";
            var snapshotLine = Utf8.GetString(manifest).Split('\n')
                .FirstOrDefault(line => line.StartsWith(snapshotPrefix, StringComparison.Ordinal));
            // An unchanged conversation remains attributable to the snapshot that last changed it.
            if (snapshotLine is not null
                && manifest.AsSpan().SequenceEqual(Utf8.GetBytes(RenderManifest(files, snapshotLine[snapshotPrefix.Length..])))
                && Directory.EnumerateFiles(target, "*", SearchOption.AllDirectories).Count() == files.Count + 1)
            {
                return;
            }
        }

        var stage = Path.Combine(_root, ".staging", folder + "-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(_root, ".recovery", folder + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(stage, "messages"));
        foreach (var file in files) WriteDurable(Path.Combine(stage, file.Path), file.Content);
        WriteDurable(Path.Combine(stage, "integrity.manifest"), RenderManifest(files, rawSnapshotId));

        Directory.CreateDirectory(Path.Combine(_root, ".transactions"));
        var transactionPath = Path.Combine(_root, ".transactions", folder + ".json");
        WriteAtomic(transactionPath, JsonSerializer.Serialize(new SwapTransaction(target, stage, backup)) + "\n");

        if (Directory.Exists(target))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            Directory.Move(target, backup);
            _observer.OnBoundary(CanonicalCommitBoundary.AfterOldConversationMoved, conversation.ConversationId);
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        Directory.Move(stage, target);
        _observer.OnBoundary(CanonicalCommitBoundary.AfterNewConversationCommitted, conversation.ConversationId);
        MarkChanged();
        DeleteDirectory(backup);
        File.Delete(transactionPath);
    }

    private void MarkChanged()
    {
        if (_controlRoot is not null) CorpusChangeMarker.Mark(_controlRoot, "canonical");
    }

    private static List<(string Path, string Content)> RenderFiles(CanonicalConversation conversation)
    {
        var files = new List<(string Path, string Content)> { ("conversation.md", RenderConversation(conversation)) };
        foreach (var message in conversation.Messages.OrderBy(item => item.Sequence))
        {
            files.Add(($"messages/{message.Sequence:D6}_{message.Role}.md", RenderMessage(message)));
        }

        foreach (var diagnostic in conversation.Diagnostics.OrderBy(item => item.Sequence))
        {
            files.Add(($"diagnostics/{diagnostic.Sequence:D6}_{diagnostic.Kind}.md", RenderDiagnostic(diagnostic)));
        }

        return files;
    }

    private static string RenderManifest(List<(string Path, string Content)> files, string rawSnapshotId)
    {
        var manifest = new StringBuilder()
            .AppendLine("AIMEM-CANONICAL-INTEGRITY v1")
            .AppendLine("Schema-Version: 1")
            .AppendLine("Generator: aimemory-canonical-v1")
            .AppendLine($"Raw-Snapshot-ID: {rawSnapshotId}")
            .AppendLine("Revision-Mode: auto-generated");
        foreach (var file in files.OrderBy(item => item.Path, StringComparer.Ordinal))
        {
            manifest.AppendLine($"File: {file.Path} sha256:{HashText(file.Content)}");
        }

        return Normalize(manifest.ToString());
    }

    private static string RenderConversation(CanonicalConversation item) =>
        Normalize($"<!-- AIMEM-CONVERSATION v1 -->\n# Conversation\n\nConversation-ID: {item.ConversationId}\nSource: {item.Source}\nSource-Thread-ID: {item.SourceThreadId}\nFirst-Seen-UTC: {Format(item.FirstSeenUtc)}\nLast-Seen-UTC: {Format(item.LastSeenUtc)}\nProject-Key: {item.ProjectKey}\nMachine-ID: {item.MachineId}\nCoverage: {item.Coverage}\nSchema-Version: 1\n\n## Summary\n");

    private static string RenderMessage(CanonicalMessage item) =>
        Normalize($"<!-- AIMEM-MESSAGE v1 -->\nMessage-ID: {item.MessageId}\nConversation-ID: {item.ConversationId}\nSequence: {item.Sequence}\nRole: {item.Role}\nTimestamp-UTC: {Format(item.TimestampUtc)}\nIngested-UTC: {Format(item.IngestedUtc)}\nSource-Event-ID: {item.SourceEventId}\nSource-Hash: {item.SourceHash}\nTrust: {item.Trust}\nSource-Provider: {item.SourceProvider}\nSource-Generation: {item.SourceGeneration}\nSource-Byte-Start: {item.SourceByteStart}\nSource-Byte-End: {item.SourceByteEnd}\nRaw-Refs: {string.Join(";", item.RawRefs)}\nSchema-Version: 1\n\n{item.Body}");

    private static string RenderDiagnostic(CanonicalDiagnostic item) =>
        Normalize($"<!-- AIMEM-DIAGNOSTIC v1 -->\nDiagnostic-Kind: {item.Kind}\nCanonical-Status: {item.Status}\nSource-Generation: {item.SourceGeneration}\nSource-Byte-Start: {item.SourceByteStart}\nSource-Byte-End: {item.SourceByteEnd}\nSource-Hash: {item.SourceHash}\nRaw-Refs: {string.Join(";", item.RawRefs)}\nSchema-Version: 1\n");

    private static void WriteDurable(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.WriteThrough);
        var bytes = Utf8.GetBytes(Normalize(content));
        output.Write(bytes);
        output.Flush(true);
    }

    private static void WriteAtomic(string path, string content)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        WriteDurable(temp, content);
        File.Move(temp, path, true);
    }

    private static string HashText(string value) =>
        Convert.ToHexString(SHA256.HashData(Utf8.GetBytes(value))).ToLowerInvariant();

    private static string Normalize(string value) => value.Replace("\r\n", "\n").Replace('\r', '\n');
    private static string Format(DateTime value) => value.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'");

    private static void DeleteDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            File.SetAttributes(file, FileAttributes.Normal);
        }
        Directory.Delete(path, true);
    }

    private sealed record SwapTransaction(string Target, string Stage, string Backup);
}
