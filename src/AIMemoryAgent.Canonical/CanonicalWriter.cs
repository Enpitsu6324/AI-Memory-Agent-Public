using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AIMemoryAgent.Canonical;

public sealed class CanonicalWriter
{
    private static readonly UTF8Encoding Utf8 = new(false);
    private readonly string _root;
    private readonly ICanonicalCommitObserver _observer;

    public CanonicalWriter(string canonicalRoot, ICanonicalCommitObserver? observer = null)
    {
        _root = Path.GetFullPath(canonicalRoot);
        _observer = observer ?? NoOpCanonicalCommitObserver.Instance;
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

            File.Delete(path);
        }
    }

    public void WriteAll(IEnumerable<CanonicalConversation> conversations, string rawSnapshotId)
    {
        using var corpusLock = CanonicalCorpusLock.AcquireWrite(_root);
        RecoverCore();
        foreach (var conversation in conversations.OrderBy(item => item.ConversationId, StringComparer.Ordinal))
        {
            WriteConversationCore(conversation, rawSnapshotId);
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
        var stage = Path.Combine(_root, ".staging", folder + "-" + Guid.NewGuid().ToString("N"));
        var backup = Path.Combine(_root, ".recovery", folder + "-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(stage);
        WriteConversationTree(stage, conversation, rawSnapshotId);

        if (Directory.Exists(target))
        {
            var integrity = new CanonicalIntegrityVerifier().VerifyConversation(target);
            if (!integrity.Passed)
            {
                DeleteDirectory(stage);
                throw new InvalidDataException("Existing Canonical conversation was modified or corrupted; automatic overwrite refused.");
            }

            if (TreesEqual(stage, target))
            {
                DeleteDirectory(stage);
                return;
            }
        }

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
        DeleteDirectory(backup);
        File.Delete(transactionPath);
    }

    private static void WriteConversationTree(string root, CanonicalConversation conversation, string rawSnapshotId)
    {
        var messages = Path.Combine(root, "messages");
        var diagnostics = Path.Combine(root, "diagnostics");
        Directory.CreateDirectory(messages);
        if (conversation.Diagnostics.Count > 0) Directory.CreateDirectory(diagnostics);

        WriteDurable(Path.Combine(root, "conversation.md"), RenderConversation(conversation));
        foreach (var message in conversation.Messages.OrderBy(item => item.Sequence))
        {
            WriteDurable(
                Path.Combine(messages, $"{message.Sequence:D6}_{message.Role}.md"),
                RenderMessage(message));
        }

        foreach (var diagnostic in conversation.Diagnostics.OrderBy(item => item.Sequence))
        {
            WriteDurable(
                Path.Combine(diagnostics, $"{diagnostic.Sequence:D6}_{diagnostic.Kind}.md"),
                RenderDiagnostic(diagnostic));
        }

        var files = Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)
            .Select(path => (Path: path, Relative: Path.GetRelativePath(root, path).Replace('\\', '/')))
            .OrderBy(item => item.Relative, StringComparer.Ordinal)
            .ToArray();
        var manifest = new StringBuilder()
            .AppendLine("AIMEM-CANONICAL-INTEGRITY v1")
            .AppendLine("Schema-Version: 1")
            .AppendLine("Generator: aimemory-canonical-v1")
            .AppendLine($"Raw-Snapshot-ID: {rawSnapshotId}")
            .AppendLine("Revision-Mode: auto-generated");
        foreach (var file in files)
        {
            using var input = new FileStream(file.Path, FileMode.Open, FileAccess.Read, FileShare.Read);
            manifest.AppendLine($"File: {file.Relative} sha256:{Convert.ToHexString(SHA256.HashData(input)).ToLowerInvariant()}");
        }

        WriteDurable(Path.Combine(root, "integrity.manifest"), manifest.ToString());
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

    private static bool TreesEqual(string left, string right)
    {
        var leftFiles = Directory.EnumerateFiles(left, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(left, path), HashFile, StringComparer.Ordinal);
        var rightFiles = Directory.EnumerateFiles(right, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(right, path), HashFile, StringComparer.Ordinal);
        return leftFiles.Count == rightFiles.Count
            && leftFiles.All(pair => rightFiles.TryGetValue(pair.Key, out var hash) && hash == pair.Value);
    }

    private static string HashFile(string path)
    {
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return Convert.ToHexString(SHA256.HashData(input));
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
