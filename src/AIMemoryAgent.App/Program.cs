using System.Text;
using AIMemoryAgent.Access;
using AIMemoryAgent.Adapters.OpenAI.Local;
using AIMemoryAgent.Adapters.OpenAI.Raw;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.Collector.OpenAI.Local;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.Gateway;
using AIMemoryAgent.MemoryCore;
using AIMemoryAgent.RawArchive;

Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);

return Run(args);

static int Run(string[] args)
{
    if (args.Length == 0 || args[0] is "--help" or "-h")
    {
        PrintUsage();
        return 0;
    }

    try
    {
        return args[0].ToLowerInvariant() switch
        {
            "doctor" => RunDoctor(args[1..]),
            "collect" => RunCollect(args[1..]),
            "canonical-build" => RunCanonicalBuild(args[1..]),
            "extraction" => RunExtraction(args[1..]),
            "migrate-memory" => RunMigrateMemory(args[1..]),
            "model-compare" => RunModelCompare(args[1..]),
            "merge-estimate" when args.Length is 3 or 5 && args[1] == "--vault" && Path.IsPathFullyQualified(args[2])
                && (args.Length == 3 || args[3] == "--ids")
                => RunMergeEstimate(args[2], args.Length == 5 ? File.ReadAllLines(args[4]).Where(line => line.Length > 0).ToArray() : null),
            _ => UnknownCommand()
        };
    }
    catch (ExtractionOperationException exception)
    {
        PrintError(exception.Code, "记忆整理操作无法完成", "待整理内容仍已保留，请根据错误代码重试。");
        return 5;
    }
    catch (ExtractionSourceException exception)
    {
        var error = ChineseExtractionText.Error(exception.Code);
        PrintError(error.Code, error.TitleZhCn, error.DescriptionZhCn);
        return 5;
    }
    catch (MemoryDomainException exception)
    {
        PrintError(exception.Code, "长期记忆操作无法完成", "现有记忆和来源证据未被修改。");
        return 5;
    }
    catch (Exception exception) when (
        exception is IOException
            or UnauthorizedAccessException
            or ArgumentException
            or InvalidDataException
            or TimeoutException)
    {
        PrintError(
            "AIMEMORY_OPERATION_FAILED",
            "操作未完成",
            "数据已按安全策略保留。请运行诊断并根据错误代码排查。");
        return 5;
    }
}

static int RunCanonicalBuild(string[] args)
{
    string? rawRoot = null;
    string? canonicalRoot = null;
    string? memoryRoot = null;
    var maximumEventBytes = OpenAiRawCanonicalAdapter.DefaultMaximumStructuredEventBytes;
    for (var index = 0; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--raw-root" when index + 1 < args.Length:
                rawRoot = args[++index];
                break;
            case "--canonical-root" when index + 1 < args.Length:
                canonicalRoot = args[++index];
                break;
            case "--memory-root" when index + 1 < args.Length:
                memoryRoot = args[++index];
                break;
            case "--max-event-bytes" when index + 1 < args.Length && int.TryParse(args[++index], out var parsed):
                maximumEventBytes = parsed;
                break;
            default:
                return InvalidOption(index);
        }
    }

    if (string.IsNullOrWhiteSpace(rawRoot) || string.IsNullOrWhiteSpace(canonicalRoot))
    {
        PrintError(
            "CANONICAL_ROOT_REQUIRED",
            "缺少必要目录",
            "必须同时提供原始归档目录和标准对话目录。");
        return 2;
    }

    memoryRoot ??= Path.Combine(Path.GetDirectoryName(Path.GetFullPath(canonicalRoot))!, "memory");
    if (RootsOverlap(rawRoot, canonicalRoot)
        || RootsOverlap(rawRoot, memoryRoot)
        || RootsOverlap(canonicalRoot, memoryRoot))
    {
        PrintError(
            "DATA_ROOTS_OVERLAP",
            "数据目录配置不安全",
            "原始归档、标准对话和长期记忆目录必须彼此分离。");
        return 2;
    }

    var result = new OpenAiRawCanonicalAdapter(rawRoot, maximumEventBytes).Build();
    var writer = new CanonicalWriter(canonicalRoot, controlRoot: Path.Combine(memoryRoot, "control"));
    writer.WriteAll(result.Items, result.RawSnapshotId);
    var verifier = new CanonicalIntegrityVerifier();
    var integrityFailures = Directory.EnumerateDirectories(
            Path.Combine(canonicalRoot, "conversations"), "conv_*", SearchOption.TopDirectoryOnly)
        .Count(path => !verifier.VerifyConversation(path).Passed);

    var pendingAdded = 0;
    var pendingTotal = 0;
    if (integrityFailures == 0)
    {
        var queue = new FilePendingExtractionQueue(memoryRoot);
        pendingAdded = new CanonicalExtractionSource(canonicalRoot, queue, SourceLabels.DisplayName).Reconcile();
        pendingTotal = queue.OutstandingCount;
    }

    Console.WriteLine("AIMEMORY_CANONICAL_BUILD_V1");
    Console.WriteLine($"原始快照标识：{result.RawSnapshotId}");
    Console.WriteLine($"原始数据字节：{result.RawBytes}");
    Console.WriteLine($"原始对象：{result.RawObjects}");
    Console.WriteLine($"原始清单：{result.RawManifests}");
    Console.WriteLine($"标准对话：{result.Conversations}");
    Console.WriteLine($"用户消息：{result.UserMessages}");
    Console.WriteLine($"助手消息：{result.AssistantMessages}");
    Console.WriteLine($"诊断记录：{result.Diagnostics}");
    Console.WriteLine($"已省略非消息事件：{result.OmittedKnownEvents}");
    Console.WriteLine($"未知事件：{result.UnknownEvents}");
    Console.WriteLine($"部分覆盖对话：{result.PartialConversations}");
    Console.WriteLine($"重复标准消息标识：{result.DuplicateMessageIds}");
    Console.WriteLine($"来源失败：{result.ProvenanceFailures}");
    Console.WriteLine($"隐藏推理泄漏：{result.HiddenReasoningLeakage}");
    Console.WriteLine($"内部上下文语义泄漏：{result.InternalOrchestrationLeakage}");
    Console.WriteLine($"内部上下文诊断省略：{result.Items.Sum(item => item.Diagnostics.Count(diagnostic => diagnostic.Kind == "internal-orchestration-context"))}");
    Console.WriteLine($"超大事件：{result.OversizedEvents}");
    Console.WriteLine($"格式错误事件：{result.MalformedEvents}");
    Console.WriteLine($"标准对话完整性失败：{integrityFailures}");
    Console.WriteLine($"新增待整理内容：{pendingAdded}");
    Console.WriteLine($"待整理内容：{pendingTotal}");
    Console.WriteLine($"峰值工作集字节：{result.PeakWorkingSetBytes}");
    return integrityFailures == 0
        && result.ProvenanceFailures == 0
        && result.HiddenReasoningLeakage == 0
        && result.InternalOrchestrationLeakage == 0
        ? 0
        : 4;
}

static int RunModelCompare(string[] args)
{
    var options = new Dictionary<string, string>(StringComparer.Ordinal);
    for (var index = 0; index < args.Length; index += 2)
    {
        var name = args[index];
        if (name is not ("--data-root" or "--efforts" or "--fixtures" or "--fake-endpoint")
            || index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1])
            || !options.TryAdd(name, args[index + 1]))
            return InvalidOption(index);
    }
    if (!options.TryGetValue("--data-root", out var dataRoot) || !options.TryGetValue("--fixtures", out var fixtures)
        || !options.TryGetValue("--efforts", out var efforts))
        return InvalidOption(0);

    Uri? endpoint = null;
    if (options.TryGetValue("--fake-endpoint", out var uri) && !Uri.TryCreate(uri, UriKind.Absolute, out endpoint))
        return InvalidOption(0);
    var output = Environment.CurrentDirectory;
    var complete = ModelCompareCommand.RunAsync(dataRoot, efforts.Split(',', StringSplitOptions.TrimEntries),
        fixtures, output, endpoint).GetAwaiter().GetResult();
    Console.WriteLine($"对照报告已写入 {Path.Combine(output, "compare-report.md")}。");
    return complete ? 0 : 4;
}

static int RunMergeEstimate(string vault, string[]? ids)
{
    CandidateMergeEstimateCommand.Run(vault, Console.Out, ids);
    return 0;
}

static int RunMigrateMemory(string[] args)
{
    string? from = null;
    string? to = null;
    for (var index = 0; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--from-data-root" when index + 1 < args.Length && from is null: from = args[++index]; break;
            case "--to" when index + 1 < args.Length && to is null: to = args[++index]; break;
            default: return InvalidOption(index);
        }
    }

    if (string.IsNullOrWhiteSpace(from) || string.IsNullOrWhiteSpace(to)
        || !Path.IsPathFullyQualified(from) || !Path.IsPathFullyQualified(to))
    {
        PrintError("MEMORY_MIGRATION_ROOTS_REQUIRED", "缺少迁移目录", "请同时指定旧数据目录和目标记忆库的绝对路径。");
        return 2;
    }

    try
    {
        var localRoot = Environment.GetEnvironmentVariable("AIMEMORY_DATA_ROOT") ?? from;
        if (!Path.IsPathFullyQualified(localRoot)) throw new ArgumentException("本机数据目录必须是绝对路径。");
        var target = VaultPaths.Resolve(localRoot, to);
        var control = Path.Combine(localRoot, "memory", "control");
        var result = MemoryVaultMigration.Migrate(from, new VaultMemoryStore(target, control,
            () => CorpusChangeMarker.Mark(control, "memory")), SourceLabels.DisplayName);
        Console.WriteLine($"记忆 {result.Memories} 条，新增修订 {result.RevisionsWritten} 份，已存在 {result.RevisionsAlreadyPresent} 份。");
        return 0;
    }
    catch (MemoryDomainException exception)
    {
        PrintError(exception.Code, "迁移未完成", exception.Message);
        return 5;
    }
    catch (Exception exception) when (exception is IOException or InvalidDataException or ArgumentException or UnauthorizedAccessException)
    {
        PrintError("MEMORY_MIGRATION_FAILED", "迁移未完成", exception.Message);
        return 5;
    }
}

static int RunExtraction(string[] args)
{
    if (args.Length == 0)
    {
        PrintError(
            "EXTRACTION_ACTION_REQUIRED",
            "缺少记忆整理操作",
            "可用操作：status、auto、pause、run、reconcile。");
        return 2;
    }

    var action = args[0].ToLowerInvariant();
    string? canonicalRoot = null;
    string? memoryRoot = null;
    var maximumItems = 100;
    for (var index = 1; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--canonical-root" when index + 1 < args.Length:
                canonicalRoot = args[++index];
                break;
            case "--memory-root" when index + 1 < args.Length:
                memoryRoot = args[++index];
                break;
            case "--max-items" when index + 1 < args.Length && int.TryParse(args[++index], out var parsed):
                maximumItems = parsed;
                break;
            default:
                return InvalidOption(index);
        }
    }

    if (string.IsNullOrWhiteSpace(canonicalRoot) || string.IsNullOrWhiteSpace(memoryRoot))
    {
        PrintError(
            "EXTRACTION_ROOT_REQUIRED",
            "缺少必要目录",
            "记忆整理命令必须提供标准对话目录和长期记忆目录。");
        return 2;
    }

    if (RootsOverlap(canonicalRoot, memoryRoot))
    {
        PrintError(
            "DATA_ROOTS_OVERLAP",
            "数据目录配置不安全",
            "标准对话与长期记忆目录必须彼此分离。");
        return 2;
    }

    var runtime = CreateExtractionRuntime(canonicalRoot, memoryRoot);
    int processed;
    switch (action)
    {
        case "status":
            break;
        case "auto":
            runtime.Scheduler.SetAutoMode();
            break;
        case "pause":
            runtime.Scheduler.PauseExtraction();
            break;
        case "reconcile":
            var added = runtime.Source.Reconcile();
            Console.WriteLine($"新增待整理内容：{added}");
            break;
        case "run":
            runtime.Source.Reconcile();
            processed = runtime.Scheduler
                .RunExtractionNowAsync(maximumItems)
                .GetAwaiter()
                .GetResult();
            Console.WriteLine($"本轮已整理：{processed}");
            break;
        default:
            PrintError(
                "EXTRACTION_ACTION_UNKNOWN",
                "无法识别记忆整理操作",
                "可用操作：status、auto、pause、run、reconcile。");
            return 2;
    }

    PrintExtractionStatus(runtime.Scheduler.GetExtractionStatus());
    return 0;
}

static ExtractionRuntime CreateExtractionRuntime(string canonicalRoot, string memoryRoot)
{
    var queue = new FilePendingExtractionQueue(memoryRoot);
    var control = new FileExtractionControlStore(memoryRoot);
    var source = new CanonicalExtractionSource(canonicalRoot, queue, SourceLabels.DisplayName);
    var controlRoot = Path.Combine(memoryRoot, "control");
    var repository = new VaultMemoryStore(Path.Combine(Path.GetDirectoryName(Path.GetFullPath(memoryRoot))!, "vault"),
        controlRoot, () => CorpusChangeMarker.Mark(controlRoot, "memory"));
    var scheduler = new ExtractionScheduler(
        queue,
        control,
        source,
        new RuleBasedMemoryCandidateExtractor(),
        new MemoryEngine(repository),
        new NeutralWorkloadDetector(),
        new AlwaysAvailableResourcePolicy());
    return new ExtractionRuntime(source, scheduler);
}

static void PrintExtractionStatus(ExtractionStatusView status)
{
    Console.WriteLine("AIMEMORY_EXTRACTION_STATUS_V1");
    Console.WriteLine($"记忆整理模式：{status.ModeTextZhCn}");
    Console.WriteLine($"记忆整理状态：{status.StateTextZhCn}");
    Console.WriteLine(status.PendingTextZhCn);
    Console.WriteLine("原始归档：继续保存");
    Console.WriteLine("标准对话：继续保存");
    if (status.Error is not null)
    {
        PrintError(status.Error.Code, status.Error.TitleZhCn, status.Error.DescriptionZhCn);
    }
}

static bool RootsOverlap(string left, string right)
{
    var leftPath = Path.GetFullPath(left).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    var rightPath = Path.GetFullPath(right).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
    if (string.Equals(leftPath, rightPath, StringComparison.OrdinalIgnoreCase)) return true;
    var leftPrefix = leftPath + Path.DirectorySeparatorChar;
    var rightPrefix = rightPath + Path.DirectorySeparatorChar;
    return leftPrefix.StartsWith(rightPrefix, StringComparison.OrdinalIgnoreCase)
        || rightPrefix.StartsWith(leftPrefix, StringComparison.OrdinalIgnoreCase);
}

static int RunDoctor(string[] args)
{
    string? codexHome = null;
    var verifyReadOnly = false;
    var maximumLineBytes = StreamingJsonlProbe.DefaultMaximumLineBytes;
    for (var index = 0; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--codex-home" when index + 1 < args.Length:
                codexHome = args[++index];
                break;
            case "--verify-read-only":
                verifyReadOnly = true;
                break;
            case "--max-line-bytes" when index + 1 < args.Length && int.TryParse(args[++index], out var parsed):
                maximumLineBytes = parsed;
                break;
            default:
                return InvalidOption(index);
        }
    }

    var report = new DoctorService().Run(codexHome, verifyReadOnly, maximumLineBytes);
    PrintDoctor(report);
    return report.Health == "ORANGE" ? 3 : report.Integrity is { Passed: false } ? 4 : 0;
}

static int RunCollect(string[] args)
{
    string? archiveRoot = null;
    string? codexHome = null;
    var chunkBytes = DurableRawCollector.DefaultChunkBytes;
    var verifySource = false;
    var verifyArchive = false;
    var validateOversized = false;

    for (var index = 0; index < args.Length; index++)
    {
        switch (args[index])
        {
            case "--archive-root" when index + 1 < args.Length:
                archiveRoot = args[++index];
                break;
            case "--codex-home" when index + 1 < args.Length:
                codexHome = args[++index];
                break;
            case "--chunk-bytes" when index + 1 < args.Length && int.TryParse(args[++index], out var parsed):
                chunkBytes = parsed;
                break;
            case "--verify-source-read-only":
                verifySource = true;
                break;
            case "--verify-archive":
                verifyArchive = true;
                break;
            case "--validate-oversized":
                validateOversized = true;
                break;
            default:
                return InvalidOption(index);
        }
    }

    if (string.IsNullOrWhiteSpace(archiveRoot))
    {
        PrintError(
            "RAW_ARCHIVE_ROOT_REQUIRED",
            "缺少原始归档目录",
            "必须显式指定私有原始归档目录。");
        return 2;
    }

    var discovery = new CodexHomeDiscovery();
    var inventoryReader = new SourceInventoryReader();
    var home = discovery.Discover(codexHome);
    var beforeInventory = inventoryReader.Read(home);
    var integrityVerifier = new SourceIntegrityVerifier();
    var sourceSnapshot = verifySource ? integrityVerifier.Capture(beforeInventory.AllFiles) : null;

    var collector = new OpenAiRawCollector(archiveRoot, chunkBytes);
    var summary = collector.ReconcileAll(codexHome);

    IntegrityReport? integrity = null;
    if (sourceSnapshot is not null)
    {
        integrity = integrityVerifier.Compare(sourceSnapshot, inventoryReader.Read(home).AllFiles);
    }

    var archiveFailures = 0;
    if (verifyArchive)
    {
        var verifier = new RawArchiveVerifier(archiveRoot);
        foreach (var file in summary.Files)
        {
            var verification = verifier.Verify(file.PathTag, file.Generation, file.Checkpoint.LastDurableByteOffset);
            if (!verification.IsContiguous || !verification.AllObjectHashesValid)
            {
                archiveFailures++;
                continue;
            }

            if (File.Exists(file.Checkpoint.SourcePathCanonical))
            {
                var sourceHash = SourcePrefixHasher.Hash(
                    file.Checkpoint.SourcePathCanonical,
                    file.Checkpoint.LastDurableByteOffset);
                if (sourceHash.Bytes != verification.VerifiedBytes
                    || !string.Equals(sourceHash.Sha256, verification.ReconstructedSha256, StringComparison.Ordinal))
                {
                    archiveFailures++;
                }
            }
        }
    }

    long oversizedLines = 0;
    if (validateOversized)
    {
        var currentInventory = inventoryReader.Read(home);
        oversizedLines = new StreamingJsonlProbe()
            .ProbeAll(currentInventory.ActiveRollouts.Concat(currentInventory.ArchivedRollouts))
            .OversizedLines;
    }

    PrintCollection(summary, archiveRoot, integrity, archiveFailures, oversizedLines, validateOversized);
    return summary.UnresolvedGaps.Count > 0
        || archiveFailures > 0
        || integrity is { Passed: false }
        ? 4
        : 0;
}

static void PrintCollection(
    RawCollectionSummary summary,
    string archiveRoot,
    IntegrityReport? integrity,
    int archiveFailures,
    long oversizedLines,
    bool oversizedValidated)
{
    var verifier = new RawArchiveVerifier(archiveRoot);
    Console.WriteLine("AIMEMORY_RAW_COLLECTION_V1");
    Console.WriteLine($"发现源文件：{summary.SourceFilesObserved}");
    Console.WriteLine($"已跳过内部会话：{summary.InternalSessionsSkipped}");
    Console.WriteLine($"发现源字节：{summary.SourceBytesObserved}");
    Console.WriteLine($"本轮持久归档字节：{summary.RawBytesCommitted}");
    Console.WriteLine($"新建原始对象：{summary.ObjectsCreated}");
    Console.WriteLine($"复用原始对象：{summary.ObjectsReused}");
    Console.WriteLine($"新建清单：{summary.ManifestsCreated}");
    Console.WriteLine($"恢复事务：{summary.TransactionsRecovered}");
    Console.WriteLine($"文件代次变化：{summary.GenerationChanges}");
    Console.WriteLine($"原始对象总数：{verifier.CountRawObjects()}");
    Console.WriteLine($"清单总数：{verifier.CountManifests()}");
    Console.WriteLine($"峰值工作集字节：{summary.PeakWorkingSetBytes}");
    Console.WriteLine($"未解决缺口：{summary.UnresolvedGaps.Count}");
    Console.WriteLine($"原始归档校验失败：{archiveFailures}");
    if (oversizedValidated)
    {
        Console.WriteLine($"超大行原始覆盖：{oversizedLines}");
    }

    if (integrity is not null)
    {
        Console.WriteLine($"源数据只读校验：{(integrity.Passed ? "通过" : "需要检查")}");
        Console.WriteLine($"源文件未变化：{integrity.Unchanged}");
        Console.WriteLine($"源文件仅追加：{integrity.AppendOnly}");
        Console.WriteLine($"源数据意外变化：{integrity.UnexpectedChanges.Count}");
    }

    foreach (var gap in summary.UnresolvedGaps)
    {
        Console.WriteLine($"数据缺口：{gap}");
    }
}

static int UnknownCommand()
{
    PrintError(
        "COMMAND_UNKNOWN",
        "无法识别命令",
        "可用命令：doctor、collect、canonical-build、extraction、migrate-memory、model-compare、merge-estimate。");
    PrintUsage();
    return 2;
}

static int InvalidOption(int index)
{
    PrintError(
        "OPTION_INVALID",
        "命令参数无效",
        $"第 {index + 1} 个参数无法识别或缺少取值。");
    return 2;
}

static void PrintError(string code, string title, string description)
{
    Console.Error.WriteLine(title);
    Console.Error.WriteLine(description);
    Console.Error.WriteLine($"错误代码：{code}");
}

static void PrintUsage()
{
    Console.WriteLine("AI 记忆 Phase D");
    Console.WriteLine("用法：");
    Console.WriteLine("  AIMemoryAgent doctor [--codex-home <目录>] [--verify-read-only] [--max-line-bytes <字节>]");
    Console.WriteLine("  AIMemoryAgent collect --archive-root <目录> [--codex-home <目录>] [--chunk-bytes <字节>]");
    Console.WriteLine("    [--verify-source-read-only] [--verify-archive] [--validate-oversized]");
    Console.WriteLine("  AIMemoryAgent canonical-build --raw-root <目录> --canonical-root <目录>");
    Console.WriteLine("    [--memory-root <目录>] [--max-event-bytes <字节>]");
    Console.WriteLine("  AIMemoryAgent extraction <status|auto|pause|run|reconcile>");
    Console.WriteLine("    --canonical-root <目录> --memory-root <目录> [--max-items <数量>]");
    Console.WriteLine("  AIMemoryAgent migrate-memory --from-data-root <旧数据目录> --to <记忆库目录>");
    Console.WriteLine("  AIMemoryAgent merge-estimate --vault <记忆库目录> [--ids <对话编号清单>]    （只读测算候选合并费用）");
    Console.WriteLine("  AIMemoryAgent model-compare --data-root <验收数据目录> --efforts <medium 或 medium,high> --fixtures <合成样本目录>");
    Console.WriteLine("默认语言：简体中文（zh-CN）");
}

static void PrintDoctor(DoctorReport report)
{
    var inventory = report.Inventory;
    var probe = report.Probe;
    Console.WriteLine("AIMEMORY_DOCTOR_V1");
    Console.WriteLine($"健康状态：{HealthText(report.Health)}");
    Console.WriteLine($"来源发现方式：{OriginText(inventory.Home.Origin)}");
    Console.WriteLine($"私有来源标识：{inventory.Home.PrivatePathTag}");
    Console.WriteLine($"来源是否为重解析点：{inventory.Home.IsReparsePoint}");
    Console.WriteLine($"活动对话文件：{inventory.ActiveRollouts.Count}");
    Console.WriteLine($"已归档对话文件：{inventory.ArchivedRollouts.Count}");
    Console.WriteLine($"会话索引存在：{inventory.SessionIndex is not null}");
    Console.WriteLine($"状态数据库数量：{inventory.StateDatabases.Count}");
    Console.WriteLine($"扫描文件：{probe.FilesScanned}");
    Console.WriteLine($"扫描字节：{probe.BytesScanned}");
    Console.WriteLine($"完整行：{probe.CompleteLines}");
    Console.WriteLine($"格式错误行：{probe.MalformedLines}");
    Console.WriteLine($"超大行：{probe.OversizedLines}");
    Console.WriteLine($"含未完成末行的文件：{probe.FilesWithPartialEof}");
    Console.WriteLine($"可见用户消息：{probe.VisibleUserMessages}");
    Console.WriteLine($"可见助手消息：{probe.VisibleAssistantMessages}");
    Console.WriteLine($"格式指纹：{probe.SchemaFingerprint}");
    foreach (var pair in probe.EventKinds.OrderBy(pair => pair.Key, StringComparer.Ordinal))
    {
        Console.WriteLine($"事件类型：{pair.Key}={pair.Value}");
    }

    Console.WriteLine($"适配器版本：{report.Runtime.AdapterVersion}");
    Console.WriteLine($"运行环境指纹：{report.Runtime.Fingerprint}");
    foreach (var client in report.Runtime.ObservedClientVersions)
    {
        Console.WriteLine($"检测到的客户端版本：{client.Key}={Sanitization.SchemaToken(client.Value)}");
    }

    if (report.Integrity is not null)
    {
        Console.WriteLine($"只读验证：{(report.Integrity.Passed ? "通过" : "需要检查")}");
        Console.WriteLine($"未变化文件：{report.Integrity.Unchanged}");
        Console.WriteLine($"仅追加文件：{report.Integrity.AppendOnly}");
        foreach (var change in report.Integrity.UnexpectedChanges)
        {
            Console.WriteLine($"完整性变化：{change.Category}:{change.PathTag}:{IntegrityText(change.Kind)}");
        }
    }

    foreach (var finding in report.Findings)
    {
        Console.WriteLine($"诊断发现：{FindingText(finding)}（{finding}）");
    }
}

static string HealthText(string health) => health switch
{
    "GREEN" => "正常",
    "YELLOW" => "需要注意",
    "ORANGE" => "采集不可用",
    "RED" => "存在数据缺口",
    _ => "状态未知"
};

static string OriginText(DiscoveryOrigin origin) => origin switch
{
    DiscoveryOrigin.Explicit => "显式指定",
    DiscoveryOrigin.CodexHomeEnvironment => "CODEX_HOME 环境变量",
    DiscoveryOrigin.UserProfileFallback => "用户配置目录",
    _ => "未知"
};

static string IntegrityText(IntegrityChangeKind kind) => kind switch
{
    IntegrityChangeKind.Unchanged => "未变化",
    IntegrityChangeKind.AppendOnly => "仅追加",
    IntegrityChangeKind.Added => "新增",
    IntegrityChangeKind.Removed => "移除",
    IntegrityChangeKind.ReplacedOrMutated => "被替换或修改",
    _ => "未知"
};

static string FindingText(string finding) => finding switch
{
    "source-home-missing" => "未找到来源目录",
    "no-rollouts-discovered" => "未发现对话文件",
    "malformed-complete-lines-observed" => "发现格式错误的完整事件",
    "oversized-lines-skipped-safely" => "超大事件已安全保留在原始归档",
    "partial-eof-pending" => "存在尚未写完的末行",
    "source-changed-during-probe" => "诊断期间来源发生了非追加变化",
    _ => "发现未分类的兼容性情况"
};

file sealed record ExtractionRuntime(
    CanonicalExtractionSource Source,
    ExtractionScheduler Scheduler);
