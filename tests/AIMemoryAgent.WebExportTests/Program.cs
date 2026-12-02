using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Adapters.WebExport.Raw;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.Collector.WebExport.Local;
using AIMemoryAgent.RawArchive;
using AIMemoryAgent.Testing;

var suite = new TestSuite("WebExport");

suite.Add("ThreePlatformsUseFilenameIdentityAndCanonicalMetadata", () =>
{
    using var fixture = new Fixture();
    Check.Equal(3, fixture.Collect().SourceFilesObserved);
    var result = fixture.Build();
    Check.Equal(3, result.Conversations);
    Check.Equal(3, result.UserMessages);
    Check.Equal(3, result.AssistantMessages);
    var ids = result.Items.Select(item => item.ConversationId);
    Check.True(ids.SequenceEqual(new[] { "web-chatgpt:Synthetic_Chat-01", "web-claude:fixture_two", "web-gemini:synthetic-03" }));

    foreach (var conversation in result.Items)
    {
        var platform = conversation.ConversationId.Split(':')[0][4..];
        Check.Equal($"web-export-{platform}", conversation.Source);
        Check.Equal("none", conversation.ProjectKey);
        Check.Equal("local-unknown", conversation.MachineId);
        Check.Equal("complete", conversation.Coverage);
        Check.Equal("user", conversation.Messages[0].Role);
        Check.Equal("assistant", conversation.Messages[1].Role);
        Check.Equal("web-export-md-v1", conversation.Messages[0].SourceProvider);
    }

    var first = result.Items[0].Messages[0];
    var bodyHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(first.Body))).ToLowerInvariant();
    var idInput = Encoding.UTF8.GetBytes($"web-chatgpt:Synthetic_Chat-01|user|2026-11-27T01:02:03.0000000Z|{bodyHash}|1");
    Check.Equal("msg_" + Convert.ToHexString(SHA256.HashData(idInput)).ToLowerInvariant()[..32], first.MessageId);
    Check.Equal("风筝怎么起飞？", first.Body);
    Check.Equal("可以先试纸板。", result.Items[2].Messages[1].Body);
    Check.False(result.Items.SelectMany(item => item.Messages).Any(message => message.Body.Contains("导出于")
        || message.Body.Contains("Exported from") || message.Body.Contains("*Model:")));
});

suite.Add("BodyHeadingsAndBothFenceStylesArePreserved", () =>
{
    using var fixture = new Fixture();
    fixture.Collect();
    var items = fixture.Build().Items;
    Check.Equal(2, items[0].Messages.Count);
    Check.Equal(2, items[1].Messages.Count);
    Check.Contains("### 风速", items[0].Messages[1].Body);
    Check.Contains("### 👤 这个标题属于正文", items[0].Messages[1].Body);
    Check.Contains("### 🤖 助手\n*2026-11-27T04:00:01.000Z*\n~~~~", items[0].Messages[1].Body);
    Check.Contains("### 👤 用户\n*2026-11-27T02:00:02.000Z*", items[1].Messages[1].Body);
});

suite.Add("TailArtifactsInBothLanguagesBecomeDiagnostics", () =>
{
    using var fixture = new Fixture();
    fixture.Collect();
    foreach (var item in fixture.Build().Items.Skip(1))
    {
        Check.Equal("artifacts", item.Diagnostics.Single().Kind);
        Check.False(item.Messages[1].Body.Contains("synthetic-omitted-", StringComparison.Ordinal));
        Check.False(item.Messages[1].Body.Contains("## Artifacts", StringComparison.Ordinal));
        Check.False(item.Messages[1].Body.Contains("## 工件", StringComparison.Ordinal));
    }
});

suite.Add("SystemMessagesAndToolActivityStayOutOfCanonicalBodies", () =>
{
    using var fixture = new Fixture();
    var path = Path.Combine(fixture.Exports, Fixture.Claude);
    var markdown = File.ReadAllText(path);
    var tail = markdown.IndexOf("## Artifacts", StringComparison.Ordinal);
    File.WriteAllText(path, markdown[..tail] + """
        ### ⚙️ System

        *2026-11-27T02:00:03.000Z*

        synthetic-system-payload

        ## Tool activity

        - synthetic-tool-payload

        Coverage: unavailable. Only provider-exposed events are represented.

        ---
        *Exported from Claude on 2026-11-27T03:00:00.000Z*
        """);
    fixture.Collect();
    var conversation = fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two");
    Check.Equal(2, conversation.Messages.Count);
    Check.False(conversation.Messages[1].Body.Contains("-payload", StringComparison.Ordinal));
    Check.True(conversation.Diagnostics.Select(diagnostic => diagnostic.Kind)
        .SequenceEqual(new[] { "system-message", "tool-activity" }));
});

suite.Add("AtomicSameNameOverwriteCreatesGenerationAndSupersedesBody", () =>
{
    using var fixture = new Fixture();
    var original = fixture.Collect().Files.Single(item => item.Checkpoint.SourcePathOriginal.EndsWith(Fixture.Claude));
    var source = Path.Combine(fixture.Exports, Fixture.Claude);
    var temporary = source + ".crdownload";
    File.WriteAllText(temporary, File.ReadAllText(source).Replace("Fold the walls inward.", "Fold the roof outward.", StringComparison.Ordinal));
    File.Move(temporary, source, overwrite: true);

    var replaced = fixture.Collect();
    Check.Equal(1, replaced.GenerationChanges);
    Check.Equal(2, replaced.Files.Single(item => item.PathTag == original.PathTag).Generation);
    var generations = new RawSnapshotReader(fixture.Archive).Pin().Sources.Where(item => item.PathTag == original.PathTag);
    Check.True(generations.Select(item => item.Generation).SequenceEqual(new[] { 1, 2 }));
    var messages = fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two").Messages;
    Check.Equal(2, messages.Count);
    Check.True(messages.All(message => message.SourceGeneration == 2));
    Check.Contains("Fold the roof outward.", messages[1].Body);
    Check.False(messages[1].Body.Contains("Fold the walls inward.", StringComparison.Ordinal));
});

suite.Add("SameIdentitySameLengthRewriteCommitsWholeNewSnapshot", () =>
{
    using var fixture = new Fixture();
    var source = Path.Combine(fixture.Exports, Fixture.Claude);
    var original = fixture.Collect().Files.Single(item => item.Checkpoint.SourcePathOriginal == source);
    var reader = new RawSnapshotReader(fixture.Archive);
    var before = reader.Pin();
    var replacement = Encoding.UTF8.GetBytes(File.ReadAllText(source)
        .Replace("Fold the walls inward.", "Fold the walls upward.", StringComparison.Ordinal));
    using (var input = new FileStream(source, FileMode.Open, FileAccess.Write))
    {
        Check.Equal(original.Checkpoint.SourceFileIdentity, new WindowsFileIdentityProvider().Read(input.SafeFileHandle).Value);
        Check.Equal(input.Length, (long)replacement.Length);
        input.Write(replacement);
    }

    var result = fixture.Collect();
    Check.Equal(3, result.SourceFilesObserved);
    Check.Equal(0, result.UnresolvedGaps.Count);
    Check.Equal((long)replacement.Length, result.RawBytesCommitted);
    Check.Equal(2, result.Files.Single(file => file.PathTag == original.PathTag).Generation);
    var generations = reader.Pin().Sources.Where(item => item.PathTag == original.PathTag).ToArray();
    Check.Equal(before.Sources.Single(item => item.PathTag == original.PathTag).Segments.Single().RawObjectSha256,
        generations[0].Segments.Single().RawObjectSha256);
    using var snapshot = reader.OpenObject(generations[1].Segments.Single());
    using var restored = new MemoryStream();
    snapshot.CopyTo(restored);
    Check.True(replacement.SequenceEqual(restored.ToArray()));
    Check.Contains("Fold the walls upward.", fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two").Messages[1].Body);
});

suite.Add("IdenticalContentAtNewPathLeavesRawAndCheckpointUntouched", () =>
{
    using var fixture = new Fixture();
    var source = Path.Combine(fixture.Exports, Fixture.Claude);
    var original = fixture.Collect().Files.Single(item => item.Checkpoint.SourcePathOriginal == source);
    var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("web-claude:fixture_two"))).ToLowerInvariant();
    Check.Equal(hash[..24], original.PathTag);
    var checkpoint = new ArchiveLayout(fixture.Archive).CheckpointPath(original.PathTag);
    var baseline = new RawSnapshotReader(fixture.Archive).Pin();
    File.SetLastWriteTimeUtc(checkpoint, new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    var checkpointTime = File.GetLastWriteTimeUtc(checkpoint);

    using var moved = new TemporaryDirectory();
    File.Copy(source, Path.Combine(moved.Path, Fixture.Claude));
    var collected = new WebExportRawCollector(fixture.Archive).ReconcileAll(moved.Path);
    Check.Equal(original.PathTag, collected.Files.Single().PathTag);
    Check.Equal(0L, collected.RawBytesCommitted);
    Check.Equal(0, collected.ManifestsCreated);
    Check.Equal(checkpointTime, File.GetLastWriteTimeUtc(checkpoint));
    Check.Equal(baseline.SnapshotId, new RawSnapshotReader(fixture.Archive).Pin().SnapshotId);

    File.AppendAllText(Path.Combine(moved.Path, Fixture.Claude), "\nSynthetic appended line.\n");
    var changed = new WebExportRawCollector(fixture.Archive).ReconcileAll(moved.Path).Files.Single();
    Check.Equal(original.PathTag, changed.PathTag);
    Check.Equal(2, changed.Generation);
    Check.Equal(new FileInfo(Path.Combine(moved.Path, Fixture.Claude)).Length, changed.RawBytesCommitted);
    Check.Equal(2, fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two").Messages[0].SourceGeneration);
});

suite.Add("EmptyReplacementStillSupersedesPreviousSnapshot", () =>
{
    using var fixture = new Fixture();
    var original = fixture.Collect().Files.Single(file => file.Checkpoint.SourcePathOriginal.EndsWith(Fixture.Claude));
    File.WriteAllText(Path.Combine(fixture.Exports, Fixture.Claude), "");
    var emptied = fixture.Collect().Files.Single(file => file.PathTag == original.PathTag);
    Check.Equal(2, emptied.Generation);
    Check.Equal(1, emptied.ManifestsCreated);
    Check.Equal(0, fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two").Messages.Count);
    Check.Equal(0, fixture.Collect().ManifestsCreated);
});

suite.Add("MessageIdsSurviveInsertionAndSeparateRepeatedKeys", () =>
{
    using var fixture = new Fixture();
    fixture.Collect();
    var original = fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two").Messages;
    var source = Path.Combine(fixture.Exports, Fixture.Claude);
    const string userHeader = "### 👤 User";
    var current = File.ReadAllText(source).ReplaceLineEndings("\n");
    var firstMessage = current.IndexOf(userHeader, StringComparison.Ordinal);
    var assistantMessage = current.IndexOf("### 🤖 ", StringComparison.Ordinal);
    var newMessage = "### 👤 User\n\n*2026-11-27T01:58:00.000Z*\n\nCut paper first.\n\n";
    current = current.Insert(assistantMessage, current[firstMessage..assistantMessage]).Insert(firstMessage, newMessage);
    File.WriteAllText(source, current.Replace("Visible messages:** 2", "Visible messages:** 4", StringComparison.Ordinal));
    fixture.Collect();
    var messages = fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two").Messages;
    Check.Equal(4, messages.Count);
    Check.Equal(original[0].MessageId, messages[1].MessageId);
    Check.Equal(original[1].MessageId, messages[3].MessageId);
    Check.Equal(messages[1].Body, messages[2].Body);
    Check.False(messages[1].MessageId == messages[2].MessageId);
});

suite.Add("OnlyMatchingTopLevelMarkdownIsCollected", () =>
{
    using var fixture = new Fixture();
    var ignored = new[] { "chatgpt-x.zip", "claude-x.md.crdownload", "other.md", "chatgpt-.md", "gemini-a.b.md", "ChatGPT-x.md" };
    foreach (var name in ignored) File.WriteAllText(Path.Combine(fixture.Exports, name), "ignored");
    var nested = Directory.CreateDirectory(Path.Combine(fixture.Exports, "nested"));
    File.WriteAllText(Path.Combine(nested.FullName, "chatgpt-nested.md"), "ignored");
    Check.Equal(3, fixture.Collect().SourceFilesObserved);
    Check.Equal(3, new RawSnapshotReader(fixture.Archive).Pin().Manifests);
});

suite.Add("CollectionLeavesSourceHashesAndTimesUnchanged", () =>
{
    using var fixture = new Fixture();
    var paths = Directory.GetFiles(fixture.Exports).Order(StringComparer.Ordinal).ToArray();
    var before = paths.Select(path => (SHA256.HashData(File.ReadAllBytes(path)), File.GetLastWriteTimeUtc(path))).ToArray();
    fixture.Collect();
    Check.Equal(0L, fixture.Collect().RawBytesCommitted);
    for (var i = 0; i < paths.Length; i++)
    {
        Check.True(before[i].Item1.SequenceEqual(SHA256.HashData(File.ReadAllBytes(paths[i]))));
        Check.Equal(before[i].Item2, File.GetLastWriteTimeUtc(paths[i]));
    }
});

suite.Add("RejectsOverlappingRootsBeforeWritingArchive", () =>
{
    using var fixture = new Fixture();
    foreach (var (archive, export) in new[]
    {
        (Path.Combine(fixture.Exports, "raw"), fixture.Exports),
        (Directory.GetParent(fixture.Exports)!.FullName, fixture.Exports),
        (fixture.Exports, fixture.Exports),
        (@"\\?\" + Path.Combine(fixture.Exports, "raw"), fixture.Exports)
    })
    {
        try
        {
            new WebExportRawCollector(archive).ReconcileAll(export);
            throw new Exception("Overlapping roots were accepted.");
        }
        catch (InvalidOperationException exception)
        {
            Check.Contains("physically separate", exception.Message);
        }
    }
    Check.False(Directory.Exists(Path.Combine(fixture.Exports, "raw")));
});

suite.Add("CountMismatchMarksConversationPartial", () =>
{
    using var fixture = new Fixture();
    var path = Path.Combine(fixture.Exports, Fixture.Claude);
    File.WriteAllText(path, File.ReadAllText(path).Replace("**Visible messages:** 2", "**Visible messages:** 3", StringComparison.Ordinal));
    fixture.Collect();
    var result = fixture.Build();
    Check.Equal(1, result.PartialConversations);
    var conversation = result.Items.Single(item => item.SourceThreadId == "fixture_two");
    Check.Equal(2, conversation.Messages.Count);
    Check.True(conversation.Diagnostics.Any(diagnostic => diagnostic.Kind == "visible-message-count-mismatch"));
});

suite.Add("CorroboratedMissingTimestampUsesEpoch", () =>
{
    using var fixture = new Fixture();
    var path = Path.Combine(fixture.Exports, Fixture.Claude);
    File.WriteAllText(path, File.ReadAllText(path).ReplaceLineEndings("\n")
        .Replace("*2026-11-27T02:00:01.000Z*\n\n", "", StringComparison.Ordinal));
    fixture.Collect();
    var conversation = fixture.Build().Items.Single(item => item.SourceThreadId == "fixture_two");
    Check.Equal("partial", conversation.Coverage);
    Check.Equal(2, conversation.Messages.Count);
    Check.Equal(DateTime.UnixEpoch, conversation.Messages[1].TimestampUtc);
    Check.True(conversation.Diagnostics.Any(diagnostic => diagnostic.Kind == "missing-timestamp"));
    Check.Contains("Fold the walls inward.", conversation.Messages[1].Body);
});

suite.Add("CanonicalBuildIsDeterministicAndWrittenFilesVerify", () =>
{
    using var fixture = new Fixture();
    fixture.Collect();
    var first = fixture.Build();
    var second = fixture.Build();
    Check.True(JsonSerializer.SerializeToUtf8Bytes(first).SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second)));

    var firstRoot = Path.Combine(fixture.Canonical, "first");
    var secondRoot = Path.Combine(fixture.Canonical, "second");
    new CanonicalWriter(firstRoot).WriteAll(first.Items, first.RawSnapshotId);
    new CanonicalWriter(secondRoot).WriteAll(second.Items, second.RawSnapshotId);
    var firstConversations = Path.Combine(firstRoot, "conversations");
    var secondConversations = Path.Combine(secondRoot, "conversations");
    var directories = Directory.GetDirectories(firstConversations);
    Check.Equal(3, directories.Length);
    foreach (var directory in directories)
    {
        var verifier = new CanonicalIntegrityVerifier();
        Check.True(verifier.VerifyConversation(directory).Passed);
        Check.True(verifier.VerifyConversation(Path.Combine(secondConversations, Path.GetFileName(directory))).Passed);
    }

    foreach (var file in Directory.EnumerateFiles(firstConversations, "*", SearchOption.AllDirectories))
    {
        var copy = Path.Combine(secondConversations, Path.GetRelativePath(firstConversations, file));
        Check.True(File.ReadAllBytes(file).SequenceEqual(File.ReadAllBytes(copy)), $"Byte mismatch for {Path.GetFileName(file)}.");
    }
});

return suite.Run();

sealed class Fixture : IDisposable
{
    public const string Claude = "claude-fixture_two.md";
    private readonly TemporaryDirectory _root = new();

    public Fixture()
    {
        Directory.CreateDirectory(Exports);
        foreach (var path in Directory.EnumerateFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures"), "*.md"))
        {
            File.Copy(path, Path.Combine(Exports, Path.GetFileName(path)));
        }
    }

    public string Exports => Path.Combine(_root.Path, "export");
    public string Archive => Path.Combine(_root.Path, "raw");
    public string Canonical => Path.Combine(_root.Path, "canonical");
    public RawCollectionSummary Collect() => new WebExportRawCollector(Archive).ReconcileAll(Exports);
    public CanonicalBuildResult Build() => new WebExportCanonicalAdapter(Archive).Build();
    public void Dispose() => _root.Dispose();
}
