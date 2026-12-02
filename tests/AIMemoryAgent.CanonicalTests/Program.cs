using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Adapters.OpenAI.Raw;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.Collector.OpenAI.Local;
using AIMemoryAgent.RawArchive;
using AIMemoryAgent.Testing;

const string approvalUpdate = "The following is the Codex agent history added since your last approval assessment.";
const string approvalRequest = "The following is the Codex agent history whose request action you are assessing.";
var suite = new TestSuite("Canonical");

suite.Add("SimpleConversationExtracted", () =>
{
    using var f = Fixture.Create(Session("t1"), Message("user", "hello"), Message("assistant", "world"));
    var result = f.Build();
    Check.Equal(1, result.Conversations);
    Check.Equal(1, result.UserMessages);
    Check.Equal(1, result.AssistantMessages);
    Check.Equal("hello", result.Items.Single().Messages[0].Body);
    Check.Equal("world", result.Items.Single().Messages[1].Body);
});

suite.Add("MultiTurnOrderingUsesRawPosition", () =>
{
    using var f = Fixture.Create(Session("t2"), Message("user", "u1"), Message("assistant", "a1"),
        Message("user", "u2"), Message("assistant", "a2"));
    var messages = f.Build().Items.Single().Messages;
    Check.Equal("u1,a1,u2,a2", string.Join(",", messages.Select(x => x.Body)));
    Check.Equal("1,2,3,4", string.Join(",", messages.Select(x => x.Sequence)));
});

suite.Add("OpenAiBuildIgnoresOtherProvidersInSharedRawArchive", () =>
{
    using var f = Fixture.Create(Session("codex"), Message("user", "only Codex"));
    var before = f.Build();
    var foreign = Path.Combine(f.Root.Path, "chatgpt-mixed.md");
    File.WriteAllText(foreign, "# Synthetic export\n\n### 👤 User\n");
    new DurableRawCollector(f.Archive).CollectFile(new RawSourceDescriptor(
        "web-export-md-v1", foreign, foreign, foreign, "foreign"));
    var after = f.Build();
    Check.Equal(before.RawSnapshotId, after.RawSnapshotId);
    Check.Equal(before.RawBytes, after.RawBytes);
    Check.Equal(0L, after.MalformedEvents);
    Check.Equal("only Codex", after.Items.Single().Messages.Single().Body);
});

suite.Add("ReplayProducesByteIdenticalCanonicalTree", () =>
{
    using var f = Fixture.Create(Session("t3"), Message("user", "repeat"), Message("assistant", "stable"));
    var result = f.Build();
    var canonical = Path.Combine(f.Root.Path, "canonical");
    var writer = new CanonicalWriter(canonical);
    writer.WriteAll(result.Items, result.RawSnapshotId);
    var before = TreeDigest(canonical);
    writer.WriteAll(f.Build().Items, result.RawSnapshotId);
    Check.Equal(before, TreeDigest(canonical));
});

suite.Add("UnchangedConversationDoesNotTouchStagingOrRevision", () =>
{
    using var f = Fixture.Create(Session("unchanged"), Message("user", "stable body"));
    var canonical = Path.Combine(f.Root.Path, "canonical");
    var control = Path.Combine(f.Root.Path, "control");
    var writer = new CanonicalWriter(canonical, controlRoot: control);
    var build = f.Build();
    writer.WriteAll(build.Items, build.RawSnapshotId);
    var staging = Path.Combine(canonical, ".staging");
    Directory.SetLastWriteTimeUtc(staging, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    var stagingTime = Directory.GetLastWriteTimeUtc(staging);
    var revision = CorpusChangeMarker.Read(control, "canonical")!;
    var before = TreeDigest(canonical);

    writer.WriteAll(build.Items, "rawsnap_other_conversation_changed");

    Check.Equal(stagingTime, Directory.GetLastWriteTimeUtc(staging));
    Check.Equal(revision, CorpusChangeMarker.Read(control, "canonical")!);
    Check.Equal(before, TreeDigest(canonical));
});

suite.Add("RawOnlyBuildHasNoLiveCodexDependency", () =>
{
    using var f = Fixture.Create(Session("t4"), Message("user", "raw only"));
    var unrelated = Path.Combine(f.Root.Path, "missing-codex-home");
    Check.False(Directory.Exists(unrelated));
    var result = new OpenAiRawCanonicalAdapter(f.Archive).Build();
    Check.Equal("raw only", result.Items.Single().Messages.Single().Body);
});

suite.Add("SourceMayBeDeletedAfterArchive", () =>
{
    using var f = Fixture.Create(Session("t5"), Message("assistant", "survives"));
    File.Delete(f.Source);
    Check.False(File.Exists(f.Source));
    Check.Equal("survives", f.Build().Items.Single().Messages.Single().Body);
});

suite.Add("UnknownEventFailsClosedWithDiagnostic", () =>
{
    using var f = Fixture.Create(Session("t6"), Message("user", "before"),
        Event("future_event", new { secret = "unknown-body" }), Message("assistant", "after"));
    var result = f.Build();
    Check.Equal(1L, result.UnknownEvents);
    Check.Equal("unknown-event", result.Items.Single().Diagnostics.Single().Kind);
    Check.Equal("before,after", string.Join(",", result.Items.Single().Messages.Select(x => x.Body)));
    Check.False(RenderedBodies(result).Contains("unknown-body", StringComparison.Ordinal));
});

suite.Add("MalformedEventFailsClosedWithDiagnostic", () =>
{
    using var f = Fixture.CreateRaw(Session("t7") + "{not-json}\n");
    var result = f.Build();
    Check.Equal(1L, result.MalformedEvents);
    Check.Equal("malformed-event", result.Items.Single().Diagnostics.Single().Kind);
});

suite.Add("HiddenReasoningNeverEntersCanonical", () =>
{
    const string marker = "HIDDEN_REASONING_MARKER_74C9";
    using var f = Fixture.Create(Session("t8"),
        ResponseItem(new { type = "reasoning", summary = new[] { new { type = "summary_text", text = marker } } }),
        Message("assistant", "visible"));
    var result = f.Build();
    Check.Equal(0, result.HiddenReasoningLeakage);
    Check.False(RenderedBodies(result).Contains(marker, StringComparison.Ordinal));
    Check.Equal("visible", result.Items.Single().Messages.Single().Body);
});

suite.Add("InternalOrchestrationContextIsDiagnosticOnly", () =>
{
    const string internalOnly = "<environment_context>\n  <cwd>D:\\private</cwd>\n</environment_context>\n<recommended_plugins>internal</recommended_plugins>";
    using var f = Fixture.Create(Session("t8-context"), Message("user", internalOnly),
        Message("user", "请解释 <environment_context> 这个标签，而不是把我隐藏。"), Message("assistant", "visible"));
    var result = f.Build();
    var conversation = result.Items.Single();
    Check.Equal(2, conversation.Messages.Count);
    Check.False(RenderedBodies(result).Contains("D:\\private", StringComparison.Ordinal));
    Check.True(RenderedBodies(result).Contains("请解释 <environment_context>", StringComparison.Ordinal));
    var diagnostic = conversation.Diagnostics.Single(item => item.Kind == "internal-orchestration-context");
    Check.True(diagnostic.Status.Contains("environment_context", StringComparison.Ordinal));
    Check.True(diagnostic.RawRefs.Count > 0);
    Check.Equal(0, result.InternalOrchestrationLeakage);
});

suite.Add("ApprovalReviewPrefixesAreDiagnosticOnlyInOrdinaryConversation", () =>
{
    foreach (var prefix in new[] { approvalUpdate, approvalRequest })
    {
        var prose = "合成用户正在讨论校准方案。引用的示例句是 " + prefix + "\n" + new string('字', 6000);
        using var f = Fixture.Create(Session("approval-mixed"), Message("user", prose),
            Message("user", "\n" + prefix + "\nSYNTHETIC_APPROVAL_HISTORY"), Message("assistant", "普通回复保留。"));
        var conversation = f.Build().Items.Single();
        Check.Equal("partial", conversation.Coverage);
        Check.True(conversation.Messages.Select(message => message.Body).SequenceEqual([prose, "普通回复保留。"]));
        var diagnostic = conversation.Diagnostics.Single();
        Check.Equal("internal-orchestration-context", diagnostic.Kind);
        Check.Equal("omitted-approval-review", diagnostic.Status);
        Check.True(diagnostic.RawRefs.Count > 0);
    }
});

suite.Add("FirstApprovalReviewUserMessageMarksWholeConversationInternal", () =>
{
    using var f = Fixture.Create(Session("approval-only"), Message("user", "<environment_context>synthetic</environment_context>"),
        Message("user", approvalRequest + "\nSYNTHETIC_APPROVAL_HISTORY"),
        Message("assistant", "合成审批回复不可见。"), Message("user", "该子会话之后的内容也不可见。"));
    var result = f.Build();
    var conversation = result.Items.Single();
    Check.Equal(CanonicalConversation.InternalCoverage, conversation.Coverage);
    Check.Equal(0, conversation.Messages.Count);
    Check.Equal(0, result.PartialConversations);
    Check.True(conversation.Diagnostics.Any(item => item.Status == "omitted-approval-review"));
});
suite.Add("LargeToolOutputIsOmitted", () =>
{
    var toolPayload = new string('x', 2 * 1024 * 1024);
    using var f = Fixture.Create(Session("t9"),
        ResponseItem(new { type = "function_call_output", call_id = "c1", output = toolPayload }),
        Message("assistant", "small-visible"));
    var result = f.Build();
    Check.Equal(1, result.AssistantMessages);
    Check.Equal("small-visible", result.Items.Single().Messages.Single().Body);
    Check.False(RenderedBodies(result).Contains(toolPayload[..100], StringComparison.Ordinal));
});

suite.Add("OversizedEventCreatesBoundedStub", () =>
{
    using var f = Fixture.Create(Session("t10"), Event("future_huge", new { data = new string('z', 4 * 1024 * 1024) }));
    GC.Collect();
    var before = GC.GetTotalMemory(true);
    var result = f.Build(1024);
    var growth = Math.Max(0, GC.GetTotalMemory(true) - before);
    Console.WriteLine($"METRIC CanonicalOversizedManagedGrowthBytes={growth}");
    Check.Equal(1L, result.OversizedEvents);
    Check.Equal("oversized-event", result.Items.Single().Diagnostics.Single().Kind);
    Check.True(growth < 16 * 1024 * 1024, $"Managed memory grew by {growth}.");
});

suite.Add("RawChunkBoundariesDoNotChangeCanonical", () =>
{
    var body = new string('b', 70 * 1024);
    using var f = Fixture.CreateUnarchived(Session("t11") + Message("assistant", body));
    var archiveA = Path.Combine(f.Root.Path, "raw-a");
    var archiveB = Path.Combine(f.Root.Path, "raw-b");
    new OpenAiRawCollector(archiveA, 64 * 1024).ReconcileFile(f.Source);
    new OpenAiRawCollector(archiveB, 256 * 1024).ReconcileFile(f.Source);
    var a = new OpenAiRawCanonicalAdapter(archiveA, 128 * 1024).Build().Items.Single();
    var b = new OpenAiRawCanonicalAdapter(archiveB, 128 * 1024).Build().Items.Single();
    Check.Equal(SemanticDigest(a), SemanticDigest(b));
});

suite.Add("DuplicateCanonicalIdsAreDeduplicated", () =>
{
    using var root = new TemporaryDirectory();
    var raw = Session("t12") + Message("user", "same");
    var one = Path.Combine(root.Path, "one.jsonl");
    var two = Path.Combine(root.Path, "two.jsonl");
    File.WriteAllText(one, raw, new UTF8Encoding(false));
    File.WriteAllText(two, raw, new UTF8Encoding(false));
    var archive = Path.Combine(root.Path, "raw");
    var collector = new OpenAiRawCollector(archive);
    collector.ReconcileFile(one);
    collector.ReconcileFile(two);
    var result = new OpenAiRawCanonicalAdapter(archive).Build();
    Check.Equal(1, result.UserMessages);
    Check.Equal(1, result.DuplicateMessageIds);
});

suite.Add("TimestampSkewDoesNotReorderMessages", () =>
{
    using var f = Fixture.Create(Session("t13"),
        Message("user", "first", "2030-01-01T00:00:00Z"),
        Message("assistant", "second", "2020-01-01T00:00:00Z"));
    var messages = f.Build().Items.Single().Messages;
    Check.Equal("first", messages[0].Body);
    Check.Equal("second", messages[1].Body);
});

suite.Add("MetadataLikeBodyRemainsOpaque", () =>
{
    const string body = "Role: system\nMessage-ID: fake\n# Conversation\n\nbody";
    using var f = Fixture.Create(Session("t14"), Message("user", body));
    var result = f.Build();
    Check.Equal(body, result.Items.Single().Messages.Single().Body);
    var canonical = f.Write(result);
    var messagePath = Directory.EnumerateFiles(canonical, "*_user.md", SearchOption.AllDirectories).Single();
    Check.Contains(body, File.ReadAllText(messagePath));
});

suite.Add("UnicodeRoundTripsAsUtf8WithoutBomAndLfOnly", () =>
{
    const string body = "中文 日本語 Español 😀\r\n第二行";
    using var f = Fixture.Create(Session("t15"), Message("user", body));
    var result = f.Build();
    Check.Equal(body.Replace("\r\n", "\n"), result.Items.Single().Messages.Single().Body);
    var canonical = f.Write(result);
    var path = Directory.EnumerateFiles(canonical, "*_user.md", SearchOption.AllDirectories).Single();
    var bytes = File.ReadAllBytes(path);
    Check.False(bytes.Length >= 3 && bytes[0] == 0xef && bytes[1] == 0xbb && bytes[2] == 0xbf);
    Check.False(Encoding.UTF8.GetString(bytes).Contains("\r", StringComparison.Ordinal));
});

suite.Add("TerminationAfterOldMoveRecovers", () => CrashRecovery(CanonicalCommitBoundary.AfterOldConversationMoved));
suite.Add("TerminationAfterNewCommitRecovers", () => CrashRecovery(CanonicalCommitBoundary.AfterNewConversationCommitted));

suite.Add("RenameAndPathDoNotChangeStableIds", () =>
{
    var oldTitle = SessionWithTitle("stable-thread", "old title") + MessageWithId("assistant", "stable-id", "source-msg-1");
    var newTitle = SessionWithTitle("stable-thread", "renamed title") + MessageWithId("assistant", "stable-id", "source-msg-1");
    using var titledA = Fixture.CreateRaw(oldTitle);
    using var titledB = Fixture.CreateRaw(newTitle, "renamed-rollout.jsonl");
    var titledMessageA = titledA.Build().Items.Single().Messages.Single();
    var titledMessageB = titledB.Build().Items.Single().Messages.Single();
    Check.Equal(titledMessageA.ConversationId, titledMessageB.ConversationId);
    Check.Equal(titledMessageA.MessageId, titledMessageB.MessageId);

    var sameRaw = Session("path-thread") + Message("assistant", "path-stable-id");
    using var pathA = Fixture.CreateRaw(sameRaw);
    using var pathB = Fixture.CreateRaw(sameRaw, "different-path.jsonl");
    var pathMessageA = pathA.Build().Items.Single().Messages.Single();
    var pathMessageB = pathB.Build().Items.Single().Messages.Single();
    Check.Equal(pathMessageA.ConversationId, pathMessageB.ConversationId);
    Check.Equal(pathMessageA.MessageId, pathMessageB.MessageId);
});

suite.Add("IdenticalTextAtDistinctEventsGetsDistinctIds", () =>
{
    using var f = Fixture.Create(Session("t19"), Message("user", "same"), Message("user", "same"));
    var messages = f.Build().Items.Single().Messages;
    Check.Equal(2, messages.Count);
    Check.False(messages[0].MessageId == messages[1].MessageId);
});

suite.Add("RegeneratedAssistantResponsesRemainDistinct", () =>
{
    using var f = Fixture.Create(Session("t20"), Message("assistant", "draft"), Message("assistant", "draft"));
    var messages = f.Build().Items.Single().Messages;
    Check.Equal(2, messages.Count);
    Check.False(messages[0].MessageId == messages[1].MessageId);
});

suite.Add("EveryRawReferenceResolvesToPinnedSnapshot", () =>
{
    using var f = Fixture.Create(Session("t21"), Message("user", "trace"), Message("assistant", "trace2"));
    var result = f.Build();
    var snapshot = new RawSnapshotReader(f.Archive).Pin();
    foreach (var item in result.Items.SelectMany(x => x.Messages).SelectMany(x => x.RawRefs))
    {
        Check.True(Resolves(item, snapshot), $"Unresolved raw reference: {item}");
    }
    Check.Equal(0, result.ProvenanceFailures);
    var rawObject = Directory.EnumerateFiles(Path.Combine(f.Archive, "objects"), "*.raw", SearchOption.AllDirectories).First();
    File.SetAttributes(rawObject, FileAttributes.Normal);
    File.AppendAllText(rawObject, "tamper");
    var rawRejected = false;
    try { _ = f.Build(); }
    catch (InvalidDataException) { rawRejected = true; }
    Check.True(rawRejected, "Corrupted Raw evidence was not rejected.");
});

suite.Add("IntegrityCorruptionIsDetectedAndOverwriteRefused", () =>
{
    using var f = Fixture.Create(Session("t22"), Message("assistant", "protected"));
    var result = f.Build();
    var canonical = f.Write(result);
    var conversation = Directory.EnumerateDirectories(Path.Combine(canonical, "conversations")).Single();
    var message = Directory.EnumerateFiles(conversation, "*.md", SearchOption.AllDirectories)
        .Single(path => Path.GetFileName(path).Contains("assistant", StringComparison.Ordinal));
    File.AppendAllText(message, "tamper");
    Check.False(new CanonicalIntegrityVerifier().VerifyConversation(conversation).Passed);
    var refused = false;
    try { new CanonicalWriter(canonical).WriteAll(result.Items, result.RawSnapshotId); }
    catch (InvalidDataException) { refused = true; }
    Check.True(refused);
});

suite.Add("PhaseCBoundariesExcludeLaterSubsystems", () =>
{
    var repository = FindRepositoryRoot(AppContext.BaseDirectory);
    var canonical = ReadTree(Path.Combine(repository, "src", "AIMemoryAgent.Canonical"));
    var adapter = ReadTree(Path.Combine(repository, "src", "AIMemoryAgent.Adapters.OpenAI.Raw"));
    foreach (var forbidden in new[] { "AIMemoryAgent.MemoryCore", "AIMemoryAgent.Access", "AIMemoryAgent.Transport",
        "AIMemoryAgent.Sync", "HttpClient", "Embedding", "MCP", "RemoteModelClient" })
    {
        Check.False((canonical + adapter).Contains(forbidden, StringComparison.OrdinalIgnoreCase),
            $"Forbidden Phase C dependency: {forbidden}");
    }
});

suite.Add("OfficialSourceRemainsByteAndMetadataUnchanged", () =>
{
    using var f = Fixture.CreateUnarchived(Session("t24") + Message("user", "read-only"));
    var beforeHash = Hash(f.Source);
    var beforeLength = new FileInfo(f.Source).Length;
    var beforeWrite = File.GetLastWriteTimeUtc(f.Source);
    File.SetAttributes(f.Source, FileAttributes.ReadOnly);
    new OpenAiRawCollector(f.Archive).ReconcileFile(f.Source);
    _ = f.Build();
    Check.True(beforeHash.SequenceEqual(Hash(f.Source)));
    Check.Equal(beforeLength, new FileInfo(f.Source).Length);
    Check.Equal(beforeWrite, File.GetLastWriteTimeUtc(f.Source));

    var repository = FindRepositoryRoot(AppContext.BaseDirectory);
    var app = Path.Combine(repository, "src", "AIMemoryAgent.App", "bin", "Release", "net8.0-windows", "AIMemoryAgent.dll");
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true };
    start.ArgumentList.Add(app);
    start.ArgumentList.Add("canonical-build");
    start.ArgumentList.Add("--raw-root");
    start.ArgumentList.Add(f.Archive);
    start.ArgumentList.Add("--canonical-root");
    var unsafeCanonical = Path.Combine(f.Archive, "canonical");
    start.ArgumentList.Add(unsafeCanonical);
    using var rejected = Process.Start(start) ?? throw new InvalidOperationException("Unable to start app.");
    rejected.WaitForExit(10_000);
    Check.Equal(2, rejected.ExitCode);
    Check.False(Directory.Exists(unsafeCanonical));
});

suite.Add("PartialEofProducesPartialConversation", () =>
{
    using var f = Fixture.CreateRaw(Session("t25") + "{\"type\":\"response_item\"");
    var result = f.Build();
    Check.Equal(1, result.PartialConversations);
    Check.Equal("partial-eof", result.Items.Single().Diagnostics.Single().Kind);
    Check.Equal("partial", result.Items.Single().Coverage);
});

return suite.Run();

static void CrashRecovery(CanonicalCommitBoundary boundary)
{
    using var root = new TemporaryDirectory();
    var canonical = Path.Combine(root.Path, "canonical");
    new CanonicalWriter(canonical).WriteConversation(CrashFixture("old"), "rawsnap_test");
    var signal = Path.Combine(root.Path, "signal.txt");
    using var process = StartCrashWorker(boundary, canonical, signal);
    if (!WaitForFile(signal, TimeSpan.FromSeconds(15)))
    {
        var detail = process.HasExited ? process.StandardError.ReadToEnd() : "worker-still-running";
        if (!process.HasExited) process.Kill(true);
        throw new InvalidOperationException($"Worker did not reach {boundary}: {detail}");
    }
    process.Kill(true);
    process.WaitForExit(10_000);
    var writer = new CanonicalWriter(canonical);
    writer.Recover();
    var conversation = Directory.EnumerateDirectories(Path.Combine(canonical, "conversations")).Single();
    Check.True(new CanonicalIntegrityVerifier().VerifyConversation(conversation).Passed);
    var body = File.ReadAllText(Directory.EnumerateFiles(conversation, "*_assistant.md", SearchOption.AllDirectories).Single());
    Check.Contains("new-after-crash", body);
    Check.False(Directory.EnumerateFiles(Path.Combine(canonical, ".transactions"), "*.json").Any());
}

static CanonicalConversation CrashFixture(string body)
{
    var id = "openai-local:crash-thread";
    var when = DateTime.UnixEpoch;
    var message = new CanonicalMessage("msg_crash", id, 1, "assistant", when, when, "raw:1:0", "sha256:test",
        "assistant-visible", "openai-local-v1", 1, 0, 10, ["rawref:openai-local-v1:test:g1:0-10"], body);
    return new CanonicalConversation(id, "openai-local-work", "crash-thread", when, when, "none",
        "local-unknown", "complete", [message], []);
}

static Process StartCrashWorker(CanonicalCommitBoundary boundary, string canonical, string signal)
{
    var repository = FindRepositoryRoot(AppContext.BaseDirectory);
    var worker = Path.Combine(repository, "tests", "AIMemoryAgent.CanonicalCrashWorker", "bin", "Release",
        "net8.0", "AIMemoryAgent.CanonicalCrashWorker.dll");
    Check.True(File.Exists(worker), "Canonical crash worker was not built.");
    var start = new ProcessStartInfo("dotnet") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true, RedirectStandardOutput = true };
    start.ArgumentList.Add(worker);
    start.ArgumentList.Add(boundary.ToString());
    start.ArgumentList.Add(canonical);
    start.ArgumentList.Add(signal);
    return Process.Start(start) ?? throw new InvalidOperationException("Unable to start crash worker.");
}

static bool WaitForFile(string path, TimeSpan timeout)
{
    var watch = Stopwatch.StartNew();
    while (watch.Elapsed < timeout)
    {
        if (File.Exists(path)) return true;
        Thread.Sleep(25);
    }
    return false;
}

static string Session(string id) => JsonSerializer.Serialize(new
{
    timestamp = "2026-08-25T00:00:00Z",
    type = "session_meta",
    payload = new { id }
}) + "\n";

static string SessionWithTitle(string id, string title) => JsonSerializer.Serialize(new
{
    timestamp = "2026-08-25T00:00:00Z",
    type = "session_meta",
    payload = new { id, title }
}) + "\n";
static string Message(string role, string text, string timestamp = "2026-08-25T00:00:01Z") =>
    JsonSerializer.Serialize(new
    {
        timestamp,
        type = "response_item",
        payload = new
        {
            type = "message",
            role,
            content = new[] { new { type = role == "user" ? "input_text" : "output_text", text } }
        }
    }) + "\n";

static string MessageWithId(string role, string text, string id) =>
    JsonSerializer.Serialize(new
    {
        timestamp = "2026-08-25T00:00:01Z",
        type = "response_item",
        payload = new
        {
            id,
            type = "message",
            role,
            content = new[] { new { type = role == "user" ? "input_text" : "output_text", text } }
        }
    }) + "\n";
static string Event(string type, object payload) =>
    JsonSerializer.Serialize(new { timestamp = "2026-08-25T00:00:02Z", type, payload }) + "\n";

static string ResponseItem(object payload) =>
    JsonSerializer.Serialize(new { timestamp = "2026-08-25T00:00:02Z", type = "response_item", payload }) + "\n";

static string RenderedBodies(CanonicalBuildResult result) =>
    string.Join("\n", result.Items.SelectMany(x => x.Messages).Select(x => x.Body));

static string SemanticDigest(CanonicalConversation conversation)
{
    var value = JsonSerializer.Serialize(new
    {
        conversation.ConversationId,
        conversation.SourceThreadId,
        conversation.Coverage,
        Messages = conversation.Messages.Select(x => new
        {
            x.MessageId, x.Sequence, x.Role, x.TimestampUtc, x.SourceEventId, x.SourceHash,
            x.SourceGeneration, x.SourceByteStart, x.SourceByteEnd, x.RawRefs, x.Body
        }),
        Diagnostics = conversation.Diagnostics
    });
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}

static string TreeDigest(string root)
{
    var committed = Path.Combine(root, "conversations");
    var parts = Directory.EnumerateFiles(committed, "*", SearchOption.AllDirectories)
        .OrderBy(path => Path.GetRelativePath(committed, path), StringComparer.Ordinal)
        .Select(path => Path.GetRelativePath(committed, path).Replace(Path.DirectorySeparatorChar, '/') + ":" + Convert.ToHexString(Hash(path)));
    return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", parts))));
}

static bool Resolves(string rawRef, PinnedRawSnapshot snapshot)
{
    var parts = rawRef.Split(':');
    if (parts.Length != 5 || parts[0] != "rawref" || !parts[3].StartsWith('g')) return false;
    if (!int.TryParse(parts[3][1..], out var generation)) return false;
    var range = parts[4].Split('-');
    if (range.Length != 2 || !long.TryParse(range[0], out var start) || !long.TryParse(range[1], out var end)) return false;
    var source = snapshot.Sources.SingleOrDefault(x => x.Provider == parts[1] && x.PathTag == parts[2] && x.Generation == generation);
    return source is not null && start >= 0 && end > start && end <= source.RawBytes
        && source.Segments.Where(x => x.EndOffset > start && x.StartOffset < end)
            .OrderBy(x => x.StartOffset).First().StartOffset <= start
        && source.Segments.Where(x => x.EndOffset > start && x.StartOffset < end)
            .OrderBy(x => x.StartOffset).Last().EndOffset >= end;
}

static byte[] Hash(string path)
{
    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
    return SHA256.HashData(stream);
}

static string ReadTree(string root) =>
    string.Join("\n", Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories).Select(File.ReadAllText));

static string FindRepositoryRoot(string start)
{
    var directory = new DirectoryInfo(start);
    while (directory is not null)
    {
        if (File.Exists(Path.Combine(directory.FullName, "AIMemoryAgent.sln"))) return directory.FullName;
        directory = directory.Parent;
    }
    throw new DirectoryNotFoundException("Repository root not found.");
}

file sealed class Fixture : IDisposable
{
    private Fixture(TemporaryDirectory root, string source, string archive)
    {
        Root = root;
        Source = source;
        Archive = archive;
    }

    public TemporaryDirectory Root { get; }
    public string Source { get; }
    public string Archive { get; }

    public static Fixture Create(params string[] lines) => CreateRaw(string.Concat(lines));

    public static Fixture CreateRaw(string raw, string fileName = "rollout-fixture.jsonl")
    {
        var fixture = CreateUnarchived(raw, fileName);
        new OpenAiRawCollector(fixture.Archive, 64 * 1024).ReconcileFile(fixture.Source);
        return fixture;
    }

    public static Fixture CreateUnarchived(string raw, string fileName = "rollout-fixture.jsonl")
    {
        var root = new TemporaryDirectory();
        var sourceDirectory = Path.Combine(root.Path, "codex-home", "sessions", "2026", "08", "25");
        Directory.CreateDirectory(sourceDirectory);
        var source = Path.Combine(sourceDirectory, fileName);
        File.WriteAllText(source, raw, new UTF8Encoding(false));
        return new Fixture(root, source, Path.Combine(root.Path, "raw"));
    }

    public CanonicalBuildResult Build(int maximumEventBytes = OpenAiRawCanonicalAdapter.DefaultMaximumStructuredEventBytes) =>
        new OpenAiRawCanonicalAdapter(Archive, maximumEventBytes).Build();

    public string Write(CanonicalBuildResult result)
    {
        var canonical = Path.Combine(Root.Path, "canonical");
        new CanonicalWriter(canonical).WriteAll(result.Items, result.RawSnapshotId);
        return canonical;
    }

    public void Dispose() => Root.Dispose();
}
