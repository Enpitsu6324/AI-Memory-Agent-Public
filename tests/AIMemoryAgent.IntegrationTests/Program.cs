using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Adapters.OpenAI.Local;
using AIMemoryAgent.Collector.OpenAI.Local;
using AIMemoryAgent.RawArchive;
using AIMemoryAgent.Testing;

var suite = new TestSuite("Integration");

suite.Add("ApprovalReviewRolloutsSkipRawAndOrdinaryRolloutKeepsAllBytes", () =>
{
    var ordinary = SessionMeta("ordinary", new { subagent = new { other = "guardian-helper" } })
        + UserEvent("普通合成请求。")
        + UserEvent(ApprovalRequestHistory() + new string('o', CodexRolloutHead.MaximumBytes));
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes(ordinary));
    var active = Path.GetDirectoryName(fixture.Source)!;
    var archived = Directory.CreateDirectory(Path.Combine(fixture.CodexHome, "archived_sessions")).FullName;
    var reviewPaths = new[] {
        Path.Combine(active, "rollout-review-update.jsonl"),
        Path.Combine(archived, "rollout-review-request.jsonl"),
        Path.Combine(active, "rollout-review-meta.jsonl"),
        Path.Combine(active, "rollout-review-meta-direct.jsonl"),
        Path.Combine(active, "rollout-review-meta-tagged.jsonl")
    };
    File.WriteAllText(reviewPaths[0], SessionMeta("update", "unknown")
        + UserEvent("<environment_context>合成环境</environment_context>")
        + UserEvent("The following is the Codex agent history added since your last approval assessment.\n合成评审。"));
    File.WriteAllText(reviewPaths[1], SessionMeta("request", "unknown") + UserEvent(ApprovalRequestHistory()));
    File.WriteAllText(reviewPaths[2], SessionMeta("metadata", new { subagent = new { other = "guardian" } })
        + UserEvent("合成消息，来源字段已经表明这场会话是审批评审。"));
    File.WriteAllText(reviewPaths[3], SessionMeta("metadata-direct", new { subagent = "GuArDiAn" }));
    File.WriteAllText(reviewPaths[4], SessionMeta("metadata-tagged", new { subagent = new { Guardian = new { } } }));
    var before = reviewPaths.Append(fixture.Source).ToDictionary(path => path,
        path => (Hash: Convert.ToHexString(Hash(path)), Mtime: File.GetLastWriteTimeUtc(path)));

    var collector = fixture.Collector();
    var progress = new List<(int Processed, int Total, int Skipped)>();
    var result = collector.ReconcileAllWithProgress(fixture.CodexHome, (processed, total, skipped) => progress.Add((processed, total, skipped)));
    Check.Equal(6, result.SourceFilesObserved);
    Check.Equal(5, result.InternalSessionsSkipped);
    Check.Equal(0, result.UnresolvedGaps.Count);
    Check.Equal((6, 6, 5), progress.Last());
    var collected = result.Files.Single();
    Check.Equal(collector.CreateDescriptor(fixture.Source).PathTag, collected.PathTag);
    AssertArchiveMatchesSource(fixture, collected);
    var archive = new DurableRawCollector(fixture.Archive);
    foreach (var path in reviewPaths) Check.True(archive.ReadCheckpoint(collector.CreateDescriptor(path).PathTag) is null);
    foreach (var pair in before)
        Check.Equal(pair.Value, (Convert.ToHexString(Hash(pair.Key)), File.GetLastWriteTimeUtc(pair.Key)));
});

suite.Add("ApprovalRolloutHeadReadsOneBoundedPrefix", () =>
{
    var eventText = "\n  " + ApprovalRequestHistory() + new string('x', 2 * CodexRolloutHead.MaximumBytes);
    using var stream = new HeadReadStream(Encoding.UTF8.GetBytes(SessionMeta("large", "unknown") + UserEvent(eventText)));
    Check.Equal(CodexRolloutKind.ApprovalReview, CodexRolloutHead.Classify(stream));
    Check.Equal(1, stream.ReadCalls);
    Check.Equal((long)CodexRolloutHead.MaximumBytes, stream.Position);
    Check.True(stream.Position < stream.Length);
});

suite.Add("GrowingApprovalRolloutWaitsForFirstUserBeforeCommitting", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes(SessionMeta("growing", "unknown")));
    var collector = fixture.Collector();
    var headerOnly = collector.ReconcileAll(fixture.CodexHome);
    Check.Equal(0, headerOnly.Files.Count);
    Check.Equal(0, headerOnly.InternalSessionsSkipped);
    Check.Equal(0, headerOnly.UnresolvedGaps.Count);
    File.AppendAllText(fixture.Source, UserEvent(ApprovalRequestHistory()));
    var review = collector.ReconcileAll(fixture.CodexHome);
    Check.Equal(0, review.Files.Count);
    Check.Equal(1, review.InternalSessionsSkipped);
    Check.Equal(0, new RawArchiveVerifier(fixture.Archive).CountManifests());
});

suite.Add("PhaseADoctorRemainsReadOnly", () =>
{
    using var temp = new TemporaryDirectory();
    var activeDirectory = Path.Combine(temp.Path, "sessions", "2026", "08", "24");
    var archiveDirectory = Path.Combine(temp.Path, "archived_sessions");
    Directory.CreateDirectory(activeDirectory);
    Directory.CreateDirectory(archiveDirectory);
    var active = Path.Combine(activeDirectory, "rollout-active.jsonl");
    var archived = Path.Combine(archiveDirectory, "rollout-archived.jsonl");
    var index = Path.Combine(temp.Path, "session_index.jsonl");
    var state = Path.Combine(temp.Path, "state_5.sqlite");
    File.WriteAllText(active, Visible("user"));
    File.WriteAllText(archived, Visible("assistant"));
    File.WriteAllText(index, "{\"id\":\"fixture\"}\n");
    File.WriteAllBytes(state, [0x53, 0x51, 0x4c]);
    var before = new[] { active, archived, index, state }.ToDictionary(path => path, Hash);
    foreach (var path in before.Keys) File.SetAttributes(path, FileAttributes.ReadOnly);

    var report = new DoctorService().Run(temp.Path, verifyReadOnly: true, maximumLineBytes: 4096);

    Check.Equal(1, report.Inventory.ActiveRollouts.Count);
    Check.Equal(1, report.Inventory.ArchivedRollouts.Count);
    Check.Equal(1L, report.Probe.VisibleUserMessages);
    Check.Equal(1L, report.Probe.VisibleAssistantMessages);
    Check.True(report.Integrity?.Passed == true);
    foreach (var pair in before) Check.True(pair.Value.SequenceEqual(Hash(pair.Key)), "Source bytes changed.");
});

suite.Add("ActiveAppendArchivesWithoutLoss", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes("first\n"));
    var collector = fixture.Collector();
    var first = collector.ReconcileFile(fixture.Source);
    File.AppendAllText(fixture.Source, "second\n");
    var second = collector.ReconcileFile(fixture.Source);
    Check.Equal(6L, first.RawBytesCommitted);
    Check.Equal(7L, second.RawBytesCommitted);
    AssertArchiveMatchesSource(fixture, second);
});

suite.Add("PartialEofFinalizesExactlyOnce", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes("{\"partial\":true"));
    var collector = fixture.Collector();
    var first = collector.ReconcileFile(fixture.Source);
    Check.True(first.Checkpoint.PendingPartialTailLength > 0);
    Check.Equal(0L, first.Checkpoint.LastCompleteBoundary);

    File.AppendAllText(fixture.Source, "}\n");
    var second = collector.ReconcileFile(fixture.Source);
    Check.Equal(0L, second.Checkpoint.PendingPartialTailLength);
    Check.Equal(second.Checkpoint.LastDurableByteOffset, second.Checkpoint.LastCompleteBoundary);

    var replay = collector.ReconcileFile(fixture.Source);
    Check.Equal(0L, replay.RawBytesCommitted);
    Check.Equal(0, replay.ManifestsCreated);
    AssertArchiveMatchesSource(fixture, replay);
});

suite.Add("ReplayCreatesNoDuplicateObjects", () =>
{
    using var fixture = RawFixture.Create(RandomNumberGenerator.GetBytes(300_000));
    var collector = fixture.Collector();
    var first = collector.ReconcileFile(fixture.Source);
    var verifier = new RawArchiveVerifier(fixture.Archive);
    var objects = verifier.CountRawObjects();
    var manifests = verifier.CountManifests();

    var replay = collector.ReconcileFile(fixture.Source);
    Check.Equal(0L, replay.RawBytesCommitted);
    Check.Equal(0, replay.ObjectsCreated);
    Check.Equal(objects, verifier.CountRawObjects());
    Check.Equal(manifests, verifier.CountManifests());
    AssertArchiveMatchesSource(fixture, replay);
});

suite.Add("TruncateCreatesNewGeneration", () =>
{
    using var fixture = RawFixture.Create(RandomNumberGenerator.GetBytes(300_000));
    var collector = fixture.Collector();
    var first = collector.ReconcileFile(fixture.Source);
    File.WriteAllText(fixture.Source, "new-generation\n");
    var second = collector.ReconcileFile(fixture.Source);
    Check.Equal(first.Generation + 1, second.Generation);
    Check.True(second.GenerationChanged);
    Check.Equal(new FileInfo(fixture.Source).Length, second.Checkpoint.LastDurableByteOffset);
    AssertArchiveMatchesSource(fixture, second);
});

suite.Add("SamePathReplacementUsesFileIdentity", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes("old\n"));
    var collector = fixture.Collector();
    var first = collector.ReconcileFile(fixture.Source);
    var moved = fixture.Source + ".moved";
    File.Move(fixture.Source, moved);
    File.WriteAllText(fixture.Source, "replacement-is-longer\n");
    var second = collector.ReconcileFile(fixture.Source);
    Check.Equal(first.Generation + 1, second.Generation);
    Check.True(second.GenerationChanged);
    Check.False(string.Equals(
        first.Checkpoint.SourceFileIdentity,
        second.Checkpoint.SourceFileIdentity,
        StringComparison.Ordinal));
    AssertArchiveMatchesSource(fixture, second);
});

suite.Add("WatcherOverflowForcesReconciliation", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes("before\n"));
    using var service = new OpenAiRawCollectorService(fixture.Collector(), fixture.CodexHome, queueCapacity: 1);
    service.StartupReconcile();
    File.AppendAllText(fixture.Source, "missed-watcher-event\n");
    service.NotifyWatcherOverflow();
    var result = service.ProcessPendingOnce();
    Check.True(result is not null);
    Check.True(result!.RawBytesCommitted > 0);
    AssertArchiveMatchesSource(fixture, result.Files.Single());
});

suite.Add("RawObjectsAndManifestsAreImmutableWithProvenance", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes("immutable-evidence\n"));
    var result = fixture.Collector().ReconcileFile(fixture.Source);
    var objectFile = Directory.EnumerateFiles(Path.Combine(fixture.Archive, "objects"), "*.raw", SearchOption.AllDirectories).Single();
    var manifestFile = Directory.EnumerateFiles(Path.Combine(fixture.Archive, "manifests"), "*.json", SearchOption.AllDirectories).Single();
    Check.True(File.GetAttributes(objectFile).HasFlag(FileAttributes.ReadOnly));
    Check.True(File.GetAttributes(manifestFile).HasFlag(FileAttributes.ReadOnly));
    Check.True(result.Checkpoint.SourceFileIdentity.StartsWith("win:", StringComparison.Ordinal));
    Check.True(result.Checkpoint.PendingPartialTailHash.StartsWith("sha256:", StringComparison.Ordinal));
    Check.Equal(new FileInfo(fixture.Source).Length, result.Checkpoint.LastObservedSize);
    Check.Equal(1, result.Generation);
});
suite.Add("SourceDeletionDoesNotRemoveRawEvidence", () =>
{
    using var fixture = RawFixture.Create(RandomNumberGenerator.GetBytes(400_000));
    var expected = Hash(fixture.Source);
    var result = fixture.Collector().ReconcileFile(fixture.Source);
    File.Delete(fixture.Source);
    var restored = Path.Combine(fixture.Root.Path, "restored", "rollout.jsonl");
    new RawArchiveVerifier(fixture.Archive).Restore(result.PathTag, result.Generation, restored);
    Check.True(expected.SequenceEqual(Hash(restored)));
});

suite.Add("UnknownSchemaStillArchivesRawBytes", () =>
{
    var raw = Encoding.UTF8.GetBytes("{\"type\":\"future_unknown\",\"opaque\":\"fixture\"}\n");
    using var fixture = RawFixture.Create(raw);
    var result = fixture.Collector().ReconcileFile(fixture.Source);
    Check.Equal((long)raw.Length, result.RawBytesCommitted);
    AssertArchiveMatchesSource(fixture, result);
});

suite.Add("StateDatabaseIsNotRequired", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes("rollout-only\n"));
    Check.False(File.Exists(Path.Combine(fixture.CodexHome, "state_5.sqlite")));
    var summary = fixture.Collector().ReconcileAll(fixture.CodexHome);
    Check.Equal(1, summary.SourceFilesObserved);
    Check.Equal(0, summary.UnresolvedGaps.Count);
    Check.True(summary.RawBytesCommitted > 0);
});

suite.Add("OversizedSingleLineUsesBoundedMemory", () =>
{
    using var fixture = RawFixture.Create([]);
    const int payloadBytes = 64 * 1024 * 1024;
    WriteLargeSingleLine(fixture.Source, payloadBytes);
    GC.Collect();
    var before = GC.GetTotalMemory(forceFullCollection: true);
    var result = fixture.Collector(1024 * 1024).ReconcileFile(fixture.Source);
    var after = GC.GetTotalMemory(forceFullCollection: true);
    var managedGrowth = Math.Max(0, after - before);
    Console.WriteLine($"METRIC OversizedManagedGrowthBytes={managedGrowth}");
    Console.WriteLine($"METRIC OversizedPeakWorkingSetBytes={Process.GetCurrentProcess().PeakWorkingSet64}");
    Check.True(managedGrowth < 16 * 1024 * 1024, $"Managed memory grew by {managedGrowth} bytes.");
    Check.Equal(new FileInfo(fixture.Source).Length, result.RawBytesCommitted);
    AssertArchiveMatchesSource(fixture, result);
});

suite.Add("ForcedProcessTerminationRecoversCriticalBoundaries", () =>
{
    foreach (var boundary in new[] { CommitBoundary.AfterRawObjectCommit, CommitBoundary.AfterManifestCommit, CommitBoundary.AfterCheckpointCommit })
    {
        using var fixture = RawFixture.Create(RandomNumberGenerator.GetBytes(600_000));
        var signal = Path.Combine(fixture.Root.Path, "signal-" + boundary + ".txt");
        using var process = StartCrashWorker(boundary, fixture, signal, 64 * 1024);
        Check.True(WaitForFile(signal, TimeSpan.FromSeconds(15)), $"Worker did not reach {boundary}.");
        process.Kill(entireProcessTree: true);
        process.WaitForExit(10_000);

        var recovered = fixture.Collector(64 * 1024).ReconcileFile(fixture.Source);
        Check.True(recovered.TransactionsRecovered >= 1, $"No transaction recovered after {boundary}.");
        AssertArchiveMatchesSource(fixture, recovered);
        var replay = fixture.Collector(64 * 1024).ReconcileFile(fixture.Source);
        Check.Equal(0L, replay.RawBytesCommitted);
        Check.Equal(0, replay.ManifestsCreated);
    }
});

suite.Add("ArchiveCannotBePlacedInsideOfficialSource", () =>
{
    using var fixture = RawFixture.Create(Encoding.UTF8.GetBytes("safe\n"));
    var unsafeArchive = Path.Combine(fixture.CodexHome, "raw-archive");
    var rejected = false;
    try
    {
        new OpenAiRawCollector(unsafeArchive).ReconcileAll(fixture.CodexHome);
    }
    catch (InvalidOperationException)
    {
        rejected = true;
    }

    Check.True(rejected);
    Check.False(Directory.Exists(unsafeArchive));
});

return suite.Run();

static string ApprovalRequestHistory() =>
    "The following is the Codex agent history whose request action you are assessing.";

static string SessionMeta(string id, object source) =>
    JsonSerializer.Serialize(new { type = "session_meta", payload = new { id, source } }) + "\n";

static string UserEvent(string text) =>
    JsonSerializer.Serialize(new
    {
        type = "response_item",
        payload = new { type = "message", role = "user", content = new[] { new { type = "input_text", text } } }
    }) + "\n";

static Process StartCrashWorker(CommitBoundary boundary, RawFixture fixture, string signal, int chunkBytes)
{
    var repository = FindRepositoryRoot(AppContext.BaseDirectory);
    var worker = Path.Combine(
        repository,
        "tests",
        "AIMemoryAgent.CrashWorker",
        "bin",
        "Release",
        "net8.0",
        "AIMemoryAgent.CrashWorker.dll");
    Check.True(File.Exists(worker), "Crash worker was not built.");

    var start = new ProcessStartInfo("dotnet")
    {
        UseShellExecute = false,
        CreateNoWindow = true
    };
    start.ArgumentList.Add(worker);
    start.ArgumentList.Add(boundary.ToString());
    start.ArgumentList.Add(fixture.Source);
    start.ArgumentList.Add(fixture.Archive);
    start.ArgumentList.Add(signal);
    start.ArgumentList.Add(chunkBytes.ToString());
    return Process.Start(start) ?? throw new InvalidOperationException("Unable to start crash worker.");
}

static bool WaitForFile(string path, TimeSpan timeout)
{
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed < timeout)
    {
        if (File.Exists(path))
        {
            return true;
        }

        Thread.Sleep(25);
    }

    return false;
}

static void AssertArchiveMatchesSource(RawFixture fixture, RawCollectionResult result)
{
    var verification = new RawArchiveVerifier(fixture.Archive)
        .Verify(result.PathTag, result.Generation, result.Checkpoint.LastDurableByteOffset);
    var source = SourcePrefixHasher.Hash(fixture.Source, result.Checkpoint.LastDurableByteOffset);
    Check.True(verification.IsContiguous);
    Check.True(verification.AllObjectHashesValid);
    Check.Equal(source.Bytes, verification.VerifiedBytes);
    Check.Equal(source.Sha256, verification.ReconstructedSha256);
}

static void WriteLargeSingleLine(string path, int payloadBytes)
{
    var buffer = Enumerable.Repeat((byte)'x', 64 * 1024).ToArray();
    using var output = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None);
    output.WriteByte((byte)'{');
    var remaining = payloadBytes;
    while (remaining > 0)
    {
        var count = Math.Min(buffer.Length, remaining);
        output.Write(buffer, 0, count);
        remaining -= count;
    }

    output.WriteByte((byte)'}');
    output.WriteByte((byte)'\n');
}

static string Visible(string role) =>
    $"{{\"type\":\"response_item\",\"payload\":{{\"type\":\"message\",\"role\":\"{role}\",\"content\":[{{\"type\":\"text\",\"text\":\"fixture\"}}]}}}}\n";

static byte[] Hash(string path)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    return SHA256.HashData(stream);
}

static string FindRepositoryRoot(string start)
{
    var directory = new DirectoryInfo(start);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "AIMemoryAgent.sln")))
        {
            return directory.FullName;
        }

        directory = directory.Parent;
    }

    throw new DirectoryNotFoundException("Repository root not found.");
}

file sealed class HeadReadStream(byte[] bytes) : MemoryStream(bytes, writable: false)
{
    public int ReadCalls { get; private set; }
    public override int Read(Span<byte> buffer)
    {
        ReadCalls++;
        return base.Read(buffer);
    }
}

file sealed class RawFixture : IDisposable
{
    private RawFixture(TemporaryDirectory root, string codexHome, string source, string archive)
    {
        Root = root;
        CodexHome = codexHome;
        Source = source;
        Archive = archive;
    }

    public TemporaryDirectory Root { get; }
    public string CodexHome { get; }
    public string Source { get; }
    public string Archive { get; }

    public static RawFixture Create(byte[] sourceBytes)
    {
        var root = new TemporaryDirectory();
        var codexHome = Path.Combine(root.Path, "codex-home");
        var session = Path.Combine(codexHome, "sessions", "2026", "08", "25");
        var archive = Path.Combine(root.Path, "raw-archive");
        Directory.CreateDirectory(session);
        var source = Path.Combine(session, "rollout-fixture.jsonl");
        File.WriteAllBytes(source, sourceBytes);
        return new RawFixture(root, codexHome, source, archive);
    }

    public OpenAiRawCollector Collector(int chunkBytes = DurableRawCollector.DefaultChunkBytes) =>
        new(Archive, chunkBytes);

    public void Dispose() => Root.Dispose();
}
