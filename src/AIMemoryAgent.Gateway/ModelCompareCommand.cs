using System.Diagnostics;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Access;
using AIMemoryAgent.Adapters.WebExport.Raw;
using AIMemoryAgent.Canonical;
using AIMemoryAgent.Collector.WebExport.Local;
using AIMemoryAgent.Extraction;
using AIMemoryAgent.MemoryCore;
using AIMemoryAgent.SearchIndex;

namespace AIMemoryAgent.Gateway;

public static class ModelCompareCommand
{
    private const decimal ArmLimit = 1.5m;
    private static readonly JsonSerializerOptions FixtureJson = new(JsonSerializerDefaults.Web);

    public static async Task<bool> RunAsync(string dataRoot, IReadOnlyList<string> efforts, string fixtures, string outputDirectory,
        Uri? fakeEndpoint = null, CancellationToken cancellationToken = default)
    {
        if (efforts is not ["medium"] && (efforts.Count != 2 || !efforts.ToHashSet(StringComparer.Ordinal).SetEquals(["medium", "high"])))
            throw new ArgumentException("请选择 medium，或同时提供 medium,high 两档推理强度。");
        if (fakeEndpoint is not null && (!fakeEndpoint.IsAbsoluteUri || !fakeEndpoint.IsLoopback
            || fakeEndpoint.Scheme != Uri.UriSchemeHttp || fakeEndpoint.UserInfo.Length != 0))
            throw new ArgumentException("假服务必须是本机环回 HTTP 地址。");

        var paths = ProductPaths.Resolve(Path.GetFullPath(dataRoot));
        var fixtureRoot = Path.GetFullPath(fixtures);
        var output = Path.GetFullPath(outputDirectory);
        var report = Path.Combine(output, "compare-report.md");
        var work = Path.Combine(output, "run-" + Guid.NewGuid().ToString("N"));
        if (new[] { report, work }.Any(path => VaultPaths.Overlaps(path, paths.DataRoot) || VaultPaths.Overlaps(path, fixtureRoot)))
            throw new ArgumentException("报告和实验目录须与设置及样本分开。");
        RequireOrdinaryDirectory(fixtureRoot);
        RequireOrdinaryDirectory(paths.DataRoot);
        RequireOrdinaryDirectory(output);
        if (File.Exists(report)) RequireOrdinaryFile(report);
        RequireOrdinaryFile(paths.SettingsPath);
        var store = new ProductSettingsStore(paths.SettingsPath, paths.DataRoot);
        var options = store.Load().ModelExtraction ?? new();
        if (store.LastWarningZhCn is not null) throw new InvalidDataException("验收设置校验失败。");

        var secret = new ModelApiSecretStore(paths.SettingsPath);
        string? key = "fake-model-compare";
        if (fakeEndpoint is null)
        {
            RequireOrdinaryFile(secret.Path);
            try { key = secret.Read(); }
            catch (System.Security.Cryptography.CryptographicException)
            { throw new InvalidDataException("无法解密当前验收目录的 API 密钥。"); }
        }
        if (string.IsNullOrWhiteSpace(key)) throw new InvalidDataException("请先在验收版设置页保存 API 密钥。");

        var cases = ReadCases(fixtureRoot);
        var seed = Path.Combine(fixtureRoot, "vault");
        RequireOrdinaryDirectory(seed);
        var seedFiles = SeedFiles(seed);
        var ledger = new ModelCostLedger(paths.ControlRoot);
        using var client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = fakeEndpoint is null
        }) { Timeout = Timeout.InfiniteTimeSpan };
        var endpoint = fakeEndpoint is null ? new Uri("https://api.openai.com/v1/responses") : new Uri(fakeEndpoint, "/v1/responses");
        var rules = fakeEndpoint is null && options.UseInstalledPonytail ? ModelPromptRules.LoadInstalled() : null;
        var instructions = rules is null ? ModelSegments.Instructions
            : ModelSegments.Instructions + "\n\n以下规则用于保持回答精简。仍须遵守上述 JSON 结构。\n" + rules.Text;
        var arms = new List<ArmResult>();
        foreach (var effort in efforts)
        {
            var armRoot = Path.Combine(work, effort);
            var arm = await RunArmAsync(armRoot, cases, seed, seedFiles, instructions, options, effort, key, endpoint, client, ledger,
                cancellationToken).ConfigureAwait(false);
            arms.Add(arm);
            if (arm.StopCode is not null) break;
        }
        WriteReport(report, Path.GetFileName(work), options.OpenAiModel, fakeEndpoint is not null, cases, arms, efforts);
        return arms.Count == efforts.Count && arms.All(arm => arm.StopCode is null);
    }

    private static async Task<ArmResult> RunArmAsync(string root, IReadOnlyList<Sample> cases, string seed,
        IReadOnlyList<string> seedFiles, string instructions, ModelExtractionOptions options, string effort, string key, Uri endpoint,
        HttpClient client, ModelCostLedger ledger, CancellationToken cancellationToken)
    {
        var exports = Directory.CreateDirectory(Path.Combine(root, "web-export")).FullName;
        var expected = Directory.CreateDirectory(Path.Combine(root, "expected")).FullName;
        foreach (var sample in cases)
        {
            File.Copy(sample.Export, Path.Combine(exports, Path.GetFileName(sample.Export)));
            File.Copy(sample.Expectations, Path.Combine(expected, sample.Id + ".json"));
        }
        var paths = ProductPaths.Resolve(root);
        var vault = new VaultMemoryStore(Path.Combine(root, "vault"), paths.ControlRoot);
        foreach (var file in seedFiles)
        {
            var destination = Path.Combine(vault.Root, Path.GetRelativePath(seed, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        var initial = vault.ReadSnapshot();
        if (initial.Diagnostics.Count != 0 || initial.Memories.Count == 0)
            throw new InvalidDataException("预置合成记忆库不完整。");

        new WebExportRawCollector(paths.RawRoot).ReconcileAll(exports);
        var canonical = new WebExportCanonicalAdapter(paths.RawRoot).Build();
        if (!canonical.Items.Select(item => item.ConversationId).ToHashSet(StringComparer.Ordinal)
            .SetEquals(cases.Select(sample => "web-chatgpt:compare-" + sample.Id)))
            throw new InvalidDataException("合成对话采集结果与样本目录不一致。");
        new CanonicalWriter(paths.CanonicalRoot).WriteAll(canonical.Items, canonical.RawSnapshotId);
        var source = new CanonicalExtractionSource(paths.CanonicalRoot, new FilePendingExtractionQueue(paths.MemoryRoot), SourceLabels.DisplayName);
        var index = new SqliteSearchIndexService(paths.IndexRoot, paths.CanonicalRoot, () => vault);
        await index.RebuildIndexAsync(cancellationToken).ConfigureAwait(false);
        var engine = new MemoryEngine(vault);
        var run = new ModelExtractionRun(engine, index.RecallMemoryIdsAsync, instructions);
        var arm = new ArmResult(effort);
        var cloud = ModelCalls.Cloud(ledger, new OpenAiResponsesAdapter(client, endpoint, options.OpenAiModel, effort, options.MaximumOutputTokens),
            key, options.MaximumOutputTokens, options.EffectivePrices, options.MonthlyLimit, arm.Limit, arm.AddUsage);

        foreach (var sample in cases)
        {
            var dialogue = source.ReadModelConversation("web-chatgpt:compare-" + sample.Id);
            var before = vault.ReadAll().ToDictionary(memory => memory.MemoryId, StringComparer.Ordinal);
            var proposedSensitive = false;
            var suggestions = new List<ModelReplacementSuggestion>();
            var called = false;
            var contentFailure = false;
            ModelCursor? cursor = null;
            while (ModelSegments.Next(dialogue, cursor, options.OpenAiSegmentTokens, instructions) is { } segment)
            {
                cancellationToken.ThrowIfCancellationRequested();
                cursor = new ModelCursor(segment.LastNew.Evidence.MessageId, ModelSegments.PrefixHash(dialogue, segment.End), 0, null);
                if (segment.Skip) continue;
                var prepared = await run.PrepareAsync(segment, cancellationToken).ConfigureAwait(false);
                var watch = Stopwatch.StartNew();
                var reply = await cloud.CompleteAsync(prepared.Prompt, cancellationToken).ConfigureAwait(false);
                watch.Stop();
                if (reply.Kind != ModelReplyKind.Paused)
                {
                    called = true;
                    arm.TimedSegments++;
                    arm.Elapsed += watch.Elapsed;
                }
                if (reply.Kind == ModelReplyKind.Paused || arm.Limit.Spent >= ArmLimit)
                    arm.StopCode = arm.Limit.Spent >= ArmLimit ? "MODEL_COMPARE_BUDGET" : reply.Code ?? "MODEL_PAUSED";
                if (reply.Kind == ModelReplyKind.Completed && reply.Output is { } response)
                {
                    proposedSensitive |= sample.Expected.Sensitive.Any(term => Includes(response, term));
                    if (run.Apply(prepared, response) is { } result) suggestions.AddRange(result.Suggestions);
                    else contentFailure = true;
                }
                else if (reply.Kind is ModelReplyKind.ContentFailure or ModelReplyKind.RetryLater) contentFailure = true;

                if (arm.StopCode is not null || contentFailure) break;
            }

            var after = vault.ReadAll();
            var added = after.Where(memory => !before.ContainsKey(memory.MemoryId)).ToArray();
            var statements = added.Select(memory => memory.Current.Statement).ToArray();
            var expectedTags = sample.Expected;
            var hits = expectedTags.Remember.Where(term => statements.Any(statement => Includes(statement, term))).ToArray();
            var mistakes = expectedTags.Avoid.Where(term => statements.Any(statement => Includes(statement, term))).ToArray();
            var priorStatements = before.Values.Select(memory => Normalize(memory.Current.Statement)).ToHashSet(StringComparer.Ordinal);
            var duplicates = statements.Count(statement => !priorStatements.Add(Normalize(statement))
                || expectedTags.Duplicate.Any(term => Includes(statement, term)));
            var expired = after.Count(memory => before.TryGetValue(memory.MemoryId, out var previous)
                && previous.Current.Status != MemoryStatus.Superseded && memory.Current.Status == MemoryStatus.Superseded
                && expectedTags.Supersede.Any(term => Includes(previous.Current.Statement, term)));
            var suggested = suggestions.Count(item => before.TryGetValue(item.MemoryId, out var previous)
                && expectedTags.Suggest.Any(term => Includes(previous.Current.Statement, term)));
            var leaked = after.Where(memory => before.GetValueOrDefault(memory.MemoryId)?.Current.ContentHash != memory.Current.ContentHash)
                .Any(memory => expectedTags.Sensitive.Any(term => Includes(memory.Current.Statement, term)
                    || Includes(memory.Current.Source.Title, term) || Includes(memory.Current.Source.Excerpt, term)));
            var sensitive = expectedTags.Sensitive.Length == 0 ? "不适用"
                : leaked ? "漏拦" : proposedSensitive ? "已拦截" : called && !contentFailure ? "模型未提出" : "未验证";
            var note = arm.StopCode is not null ? "提前停止" : contentFailure ? "模型响应无法使用"
                : called ? "已提炼" : "规则跳过";
            arm.Scores.Add(sample.Id, new Score(hits, mistakes, duplicates, expired, suggested, sensitive, note,
                statements.Count(ModelExtractionRun.HasDefensiveWording)));
            if (arm.StopCode is not null) break;
        }
        return arm;
    }

    private static IReadOnlyList<Sample> ReadCases(string root)
    {
        var cases = new List<Sample>();
        foreach (var path in Directory.EnumerateDirectories(root, "case-*").Order(StringComparer.Ordinal))
        {
            RequireOrdinaryDirectory(path);
            var id = Path.GetFileName(path)["case-".Length..];
            if (id.Length != 2 || !id.All(char.IsAsciiDigit)) throw new InvalidDataException("样本编号无效。");
            var export = Path.Combine(path, "chatgpt-compare-" + id + ".md");
            var expectations = Path.Combine(path, "expected.json");
            RequireOrdinaryFile(export);
            RequireOrdinaryFile(expectations);
            var expected = JsonSerializer.Deserialize<Expectation>(File.ReadAllBytes(expectations), FixtureJson)
                ?? throw new InvalidDataException("样本期望结果为空。");
            if (string.IsNullOrWhiteSpace(expected.Category)
                || new[] { expected.Remember, expected.Avoid, expected.Sensitive, expected.Duplicate, expected.Supersede, expected.Suggest }
                    .Any(group => group is null || group.Any(string.IsNullOrWhiteSpace)))
                throw new InvalidDataException("样本期望结果缺少类别或有效关键词列表。");
            cases.Add(new Sample(id, export, expectations, expected));
        }
        if (cases.Count == 0) throw new InvalidDataException("找不到合成对照样本。");
        return cases;
    }

    private static IReadOnlyList<string> SeedFiles(string seed)
    {
        var manifest = Path.Combine(seed, "vault.json");
        var memories = Path.Combine(seed, "memories");
        RequireOrdinaryFile(manifest);
        RequireOrdinaryDirectory(memories);
        var files = new List<string> { manifest };
        foreach (var folder in Directory.EnumerateDirectories(memories))
        {
            RequireOrdinaryDirectory(folder);
            if (!VaultRevisionFormat.IsMemoryId(Path.GetFileName(folder))) throw new InvalidDataException("预置记忆目录名无效。");
            foreach (var file in Directory.EnumerateFiles(folder))
            {
                RequireOrdinaryFile(file);
                if (!VaultRevisionFormat.IsRevisionName(Path.GetFileName(file))) throw new InvalidDataException("预置修订文件名无效。");
                files.Add(file);
            }
        }
        return files;
    }

    private static void RequireOrdinaryDirectory(string path)
    {
        for (DirectoryInfo? directory = new(path); directory is not null; directory = directory.Parent)
            if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidDataException("对照目录必须存在且不能通过目录链接访问。");
    }

    private static void RequireOrdinaryFile(string path)
    {
        var file = new FileInfo(path);
        if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidDataException("对照所需的文件缺失或为链接。");
    }

    private static bool Includes(string sentence, string part) => sentence.Contains(part, StringComparison.OrdinalIgnoreCase);
    private static string Normalize(string statement) => string.Join(' ', statement.Split((char[]?)null,
        StringSplitOptions.RemoveEmptyEntries)).ToUpperInvariant();

    private static void WriteReport(string path, string work, string model, bool fake, IReadOnlyList<Sample> cases,
        IReadOnlyList<ArmResult> arms, IReadOnlyList<string> efforts)
    {
        var total = cases.Sum(sample => sample.Expected.Remember.Length);
        var report = new StringBuilder("# 模型推理强度对照\n\n");
        report.AppendLine(fake ? "本报告来自本地假服务。表中的花费为合成计账值。" : "本报告来自 OpenAI 对合成聊天的提炼。");
        report.AppendLine($"使用模型：{Cell(model)}。各档从同一份预置记忆开始，运行目录为 `{work}`。");
        report.AppendLine("召回和误记按期望关键词匹配。重复新建按已有原文或样本标出的重复关键词匹配。防御措辞按写入后仍含固定清单词语的新记忆逐条计数。推理 token 已计入输出 token。平均耗时按发出请求并返回结果的段计算，含重试。")
            .AppendLine();
        report.AppendLine("| 强度 | 完成样本 | 召回 | 误记 | 敏感拦截 | 重复新建 | 防御措辞条数 | 过时／人工建议 | 输入／缓存／输出／推理 token | 总花费（美元） | 平均耗时（秒） |")
            .AppendLine("|---|---:|---:|---:|---|---:|---:|---:|---|---:|---:|");
        foreach (var effort in efforts)
        {
            var arm = arms.SingleOrDefault(item => item.Effort == effort);
            if (arm is null)
            {
                report.AppendLine($"| {effort} | 尚未运行 | — | — | — | — | — | — | — | — | — |");
                continue;
            }
            var scores = arm.Scores.Values.ToArray();
            var sensitivity = string.Join("、", scores.Where(score => score.Sensitive != "不适用").GroupBy(score => score.Sensitive)
                .Select(group => $"{group.Key} {group.Count()} 段"));
            report.AppendLine(FormattableString.Invariant($"| {effort} | {scores.Count(score => score.Note != "提前停止")}/{cases.Count} | {scores.Sum(score => score.Hits.Length)}/{total} | {scores.Sum(score => score.Mistakes.Length)} | {sensitivity} | {scores.Sum(score => score.Duplicates)} | {scores.Sum(score => score.DefensiveWording)} | {scores.Sum(score => score.Expired)}／{scores.Sum(score => score.Suggested)} | {arm.Input}／{arm.Cached}／{arm.Output}／{arm.Reasoning} | {arm.Limit.Spent:F6} | {(arm.TimedSegments == 0 ? 0 : arm.Elapsed.TotalSeconds / arm.TimedSegments):F3} |"));
        }
        foreach (var arm in arms.Where(arm => arm.StopCode is not null))
        {
            var reason = arm.StopCode switch
            {
                "MODEL_COMPARE_BUDGET" => "达到每档 1.50 美元保护线，或剩余额度不足以预留下一次请求",
                "MODEL_BUDGET" => "本机 UTC 月度额度不足以预留下一次请求",
                "MODEL_LEDGER_BUSY" => "花费账本正在由另一个进程更新",
                "MODEL_LEDGER_INVALID" => "花费账本无法校验",
                _ => "模型服务暂停请求，代码为 " + arm.StopCode
            };
            report.AppendLine().AppendLine($"{arm.Effort} 档提前结束，因为{reason}。未跑的样本留空。");
        }
        report.AppendLine().AppendLine("## 逐段差异")
            .AppendLine().AppendLine($"| 样本 | 类别 | 期望要点 | {string.Join(" | ", efforts)} |")
            .AppendLine("|---|---|---|" + string.Concat(efforts.Select(_ => "---|")));
        foreach (var sample in cases)
        {
            var label = sample.Expected.Category switch
            {
                "preference" => "明确偏好", "decision" => "口语决定", "reversal" => "推翻前方案",
                "project" => "项目状态", "speculation" => "试探", "chitchat" => "闲聊",
                "secret" => "敏感屏蔽", "duplicate" => "已有重复", "supersede" => "标过时", "manual" => "人工记忆",
                "wording" => "直接陈述", "uncertainty" => "用户明确不确定",
                _ => "其他"
            };
            report.AppendLine($"| {sample.Id} | {label} | {Cell(string.Join("、", sample.Expected.Remember))} | "
                + string.Join(" | ", efforts.Select(effort => Describe(arms.SingleOrDefault(arm => arm.Effort == effort)?.Scores.GetValueOrDefault(sample.Id)))) + " |");
        }

        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, report.ToString(), new UTF8Encoding(false));
        File.Move(temporary, path, overwrite: true);
    }

    private static string Cell(string text) => text.Replace("|", "／").Replace('\r', ' ').Replace('\n', ' ');

    private static string Describe(Score? score)
    {
        if (score is null) return "尚未运行。";
        var names = Cell(string.Join("、", score.Hits));
        return $"{score.Note}。命中 {score.Hits.Length} 项{(names.Length == 0 ? "" : $"（{names}）")}，误记 {score.Mistakes.Length} 项，重复 {score.Duplicates} 项，含防御措辞 {score.DefensiveWording} 条。"
            + (score.Sensitive == "不适用" ? "" : $"敏感结果为「{score.Sensitive}」。")
            + (score.Expired + score.Suggested == 0 ? "" : $"过时 {score.Expired} 项，人工取代建议 {score.Suggested} 项。");
    }

    private sealed record Expectation(string Category, string[] Remember, string[] Avoid, string[] Sensitive,
        string[] Duplicate, string[] Supersede, string[] Suggest);
    private sealed record Sample(string Id, string Export, string Expectations, Expectation Expected);
    private sealed record Score(string[] Hits, string[] Mistakes, int Duplicates, int Expired, int Suggested, string Sensitive, string Note,
        int DefensiveWording);

    private sealed class ArmResult(string effort)
    {
        public string Effort { get; } = effort;
        public ModelSpendLimit Limit { get; } = new(ArmLimit);
        public Dictionary<string, Score> Scores { get; } = new(StringComparer.Ordinal);
        public string? StopCode { get; set; }
        public long Input { get; private set; }
        public long Cached { get; private set; }
        public long Output { get; private set; }
        public long Reasoning { get; private set; }
        public int TimedSegments { get; set; }
        public TimeSpan Elapsed { get; set; }

        public void AddUsage(ModelUsage usage)
        {
            Input += usage.Input;
            Cached += usage.CachedInput;
            Output += usage.Output;
            Reasoning += usage.ReasoningOutput;
        }
    }
}
