using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Access;
using AIMemoryAgent.MemoryCore;

namespace AIMemoryAgent.Gateway;

internal sealed class ProductSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _dataRoot;
    private string? _lastWarningZhCn;
    internal string? DefaultWebExportDirectoryOverride { get; set; }

    public ProductSettingsStore(string path, string dataRoot)
    {
        _path = Path.GetFullPath(path);
        _dataRoot = Path.GetFullPath(dataRoot);
    }

    public string? LastWarningZhCn { get { lock (_gate) return _lastWarningZhCn; } }

    public ProductSettings Load()
    {
        lock (_gate)
        {
            if (!File.Exists(_path)) return Defaults();
            try
            {
                var json = File.ReadAllText(_path, Encoding.UTF8);
                using var document = JsonDocument.Parse(json);
                var schema = document.RootElement.GetProperty("SchemaVersion").GetInt32();
                if (schema == 1)
                {
                    var envelope = JsonSerializer.Deserialize<LegacySettingsEnvelope>(json, Json) ?? throw new InvalidDataException();
                    var serialized = JsonSerializer.Serialize(envelope.Settings, Json);
                    if (envelope.ContentHash != Hash(serialized)) throw new InvalidDataException();
                    _lastWarningZhCn = null;
                    return Validate(Migrate(envelope.Settings));
                }
                if (schema == 2)
                {
                    var envelope = JsonSerializer.Deserialize<V2SettingsEnvelope>(json, Json) ?? throw new InvalidDataException();
                    var serialized = JsonSerializer.Serialize(envelope.Settings, Json);
                    if (envelope.ContentHash != Hash(serialized)) throw new InvalidDataException();
                    _lastWarningZhCn = null;
                    return Validate(Migrate(envelope.Settings));
                }
                if (schema is not (3 or 4 or 5 or 6 or ProductSettingsDefaults.CurrentSchemaVersion)) throw new InvalidDataException();
                var current = JsonSerializer.Deserialize<SettingsEnvelope>(json, Json) ?? throw new InvalidDataException();
                var currentSerialized = JsonSerializer.Serialize(current.Settings, Json);
                if (current.ContentHash != Hash(currentSerialized)) throw new InvalidDataException();
                _lastWarningZhCn = null;
                return Validate(schema < ProductSettingsDefaults.CurrentSchemaVersion
                    ? current.Settings with
                    {
                        SchemaVersion = ProductSettingsDefaults.CurrentSchemaVersion,
                        WebExportDirectory = schema == 3 ? DefaultWebExportDirectory() : current.Settings.WebExportDirectory
                    }
                    : current.Settings);
            }
            catch (Exception exception) when (exception is JsonException or IOException or InvalidDataException or KeyNotFoundException)
            {
                _lastWarningZhCn = "设置文件已损坏或无法验证，当前已安全使用默认设置；原文件未被删除。保存设置后会写入新的版本化配置。";
                return Defaults();
            }
        }
    }

    public void Save(ProductSettings settings)
    {
        lock (_gate)
        {
            settings = Validate(settings with { SchemaVersion = ProductSettingsDefaults.CurrentSchemaVersion });
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var serialized = JsonSerializer.Serialize(settings, Json);
            var envelope = new SettingsEnvelope(ProductSettingsDefaults.CurrentSchemaVersion, settings, Hash(serialized));
            var temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(envelope, Json) + Environment.NewLine, new UTF8Encoding(false));
            using (var stream = new FileStream(temporary, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) stream.Flush(true);
            File.Move(temporary, _path, true);
            _lastWarningZhCn = null;
        }
    }

    private ProductSettings Defaults() => new(
        ProductSettingsDefaults.CurrentSchemaVersion, _dataRoot, false, ExtractionPolicyMode.LightLoad, 25, 15,
        ProductSettingsDefaults.HeavyProcessNames.ToArray(), ExtractionIntensity.Balanced, 5, 35, 55, 30, 10, 2, 85, true, 250, 5,
        DefaultWebExportDirectory(), true, Path.Combine(_dataRoot, "vault"), new ModelExtractionOptions());

    private ProductSettings Migrate(LegacyProductSettings legacy) => Defaults() with
    {
        StartupEnabled = legacy.StartupEnabled,
        ExtractionPolicy = MigratePolicy(legacy.ExtractionPolicy),
        ExtractionBatchSize = legacy.ExtractionBatchSize,
        ActiveUserBatchSize = Math.Clamp(Math.Min(5, legacy.ExtractionBatchSize), 1, 25),
        ExtractionPauseSeconds = legacy.ExtractionPauseSeconds,
        HeavyProcessNames = legacy.HeavyProcessNames is { Count: > 0 }
            ? legacy.HeavyProcessNames
            : ProductSettingsDefaults.HeavyProcessNames.ToArray()
    };

    private ProductSettings Migrate(V2ProductSettings legacy) => new(
        ProductSettingsDefaults.CurrentSchemaVersion,
        _dataRoot,
        legacy.StartupEnabled,
        MigratePolicy(legacy.ExtractionPolicy),
        legacy.ExtractionBatchSize,
        legacy.ExtractionPauseSeconds,
        legacy.HeavyProcessNames,
        legacy.ExtractionIntensity,
        legacy.UserIdleMinutes,
        legacy.CpuStartThresholdPercent,
        legacy.CpuPauseThresholdPercent,
        legacy.StartConditionDurationSeconds,
        legacy.PauseConditionDurationSeconds,
        legacy.MinimumAvailableMemoryGb,
        legacy.MaximumMemoryPressurePercent,
        legacy.DetectHeavyProcesses,
        legacy.ManualRunItemBudget,
        Math.Clamp(Math.Min(5, legacy.ExtractionBatchSize), 1, 25),
        DefaultWebExportDirectory());

    private static ExtractionPolicyMode MigratePolicy(ExtractionPolicyMode legacy) =>
        legacy == ExtractionPolicyMode.ManualOnly ? ExtractionPolicyMode.ManualOnly : ExtractionPolicyMode.LightLoad;

    private ProductSettings Validate(ProductSettings settings)
    {
        if (settings.SchemaVersion != ProductSettingsDefaults.CurrentSchemaVersion || string.IsNullOrWhiteSpace(settings.DataRoot) ||
            Path.GetFullPath(settings.DataRoot) != _dataRoot)
            throw new ProductGatewayException("SETTINGS_DATA_ROOT_INVALID", "数据目录不能在当前窗口中更改。");
        if (!Enum.IsDefined(settings.ExtractionPolicy) || !Enum.IsDefined(settings.ExtractionIntensity))
            throw new ProductGatewayException("SETTINGS_MODE_INVALID", "自动整理模式或强度无法识别。");
        if (settings.ExtractionBatchSize is < 1 or > 100 || settings.ActiveUserBatchSize is < 1 or > 25 || settings.ActiveUserBatchSize > settings.ExtractionBatchSize ||
            settings.ExtractionPauseSeconds is < 5 or > 3600 || settings.ManualRunItemBudget is < 25 or > 100000)
            throw new ProductGatewayException("SETTINGS_RANGE_INVALID", "活跃/空闲批次、手动预算或批次间隔超出允许范围；活跃批次不能大于空闲批次。");
        if (settings.UserIdleMinutes is < 0 or > 240 || settings.CpuStartThresholdPercent is < 1 or > 95 ||
            settings.CpuPauseThresholdPercent is < 2 or > 100 || settings.CpuPauseThresholdPercent <= settings.CpuStartThresholdPercent ||
            settings.StartConditionDurationSeconds is < 0 or > 3600 || settings.PauseConditionDurationSeconds is < 0 or > 3600 ||
            !double.IsFinite(settings.MinimumAvailableMemoryGb) || settings.MinimumAvailableMemoryGb is < 0.25 or > 1024 ||
            settings.MaximumMemoryPressurePercent is < 10 or > 99)
            throw new ProductGatewayException("SETTINGS_IDLE_POLICY_INVALID", "系统空闲策略超出允许范围；CPU 暂停阈值必须高于开始阈值。");
        var names = (settings.HeavyProcessNames ?? Array.Empty<string>())
            .Select(name => Path.GetFileNameWithoutExtension(name?.Trim() ?? ""))
            .Where(name => name.Length is > 0 and <= 128)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();
        string vaultRoot;
        try { vaultRoot = VaultPaths.Resolve(_dataRoot, settings.VaultRoot); }
        catch (ArgumentException exception)
        {
            throw new ProductGatewayException("VAULT_ROOT_INVALID", "记忆库需与 Raw、Canonical、索引及旧记忆目录分开。", exception);
        }
        return settings with
        {
            DataRoot = _dataRoot,
            HeavyProcessNames = names,
            WebExportDirectory = Environment.ExpandEnvironmentVariables(settings.WebExportDirectory?.Trim() ?? ""),
            CloseToTray = settings.CloseToTray ?? true,
            VaultRoot = vaultRoot,
            ModelExtraction = ValidateModelOptions(settings.ModelExtraction ?? new())
        };
    }

    internal static ModelExtractionOptions ValidateModelOptions(ModelExtractionOptions options)
    {
        var cloudModel = options.OpenAiModel?.Trim() ?? "";
        var localModel = options.LocalModel?.Trim() ?? "";
        var address = options.LocalAddress?.Trim() ?? "";
        var prices = options.EffectivePrices;
        if (!Enum.IsDefined(options.Provider) || !Enum.IsDefined(options.AtLimit)
            || options.ReasoningEffort is not ("low" or "medium" or "high" or "xhigh" or "max" or "none")
            || cloudModel.Length is < 1 or > 200 || localModel.Length > 200
            || !Uri.TryCreate(address, UriKind.Absolute, out var local) || !local.IsLoopback
            || local.Scheme is not ("http" or "https") || local.UserInfo.Length != 0
            || options.OpenAiSegmentTokens is < 2048 or > 1_000_000 || options.LocalSegmentTokens is < 2048 or > 1_000_000
            || options.MaximumOutputTokens is < 128 or > 128_000 || options.MonthlyLimit is < 0 or > 100
            || prices.Input <= 0 || prices.Cached < 0 || prices.Output <= 0 || prices.LongInput <= 0
            || prices.LongCached < 0 || prices.LongOutput <= 0
            || new[] { prices.Input, prices.Cached, prices.Output, prices.LongInput, prices.LongCached, prices.LongOutput }.Any(price => price > 10000))
            throw new ProductGatewayException("MODEL_SETTINGS_INVALID", "请检查模型、推理强度、本机地址、分段上限、价格和月度预算。");
        return options with { OpenAiModel = cloudModel, LocalModel = localModel, LocalAddress = address };
    }

    private string DefaultWebExportDirectory()
    {
        if (DefaultWebExportDirectoryOverride is not null) return DefaultWebExportDirectoryOverride;
        if (_path.Equals(Path.Combine(_dataRoot, "settings-v1.json"), StringComparison.OrdinalIgnoreCase))
            return "";

        var downloadsId = new Guid("374DE290-123F-4565-9164-39C4925E467B");
        const uint dontVerify = 0x4000;
        var result = SHGetKnownFolderPath(in downloadsId, dontVerify, IntPtr.Zero, out var pointer);
        try
        {
            var downloads = result == 0 ? Marshal.PtrToStringUni(pointer) : null;
            return string.IsNullOrEmpty(downloads) ? "" : Path.Combine(downloads, "AI_Chats");
        }
        finally { Marshal.FreeCoTaskMem(pointer); }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath(in Guid folderId, uint flags, IntPtr token, out IntPtr path);

    private static string Hash(string value) => "sha256:" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    private sealed record SettingsEnvelope(int SchemaVersion, ProductSettings Settings, string ContentHash);
    private sealed record V2SettingsEnvelope(int SchemaVersion, V2ProductSettings Settings, string ContentHash);
    private sealed record V2ProductSettings(
        int SchemaVersion,
        string DataRoot,
        bool StartupEnabled,
        ExtractionPolicyMode ExtractionPolicy,
        int ExtractionBatchSize,
        int ExtractionPauseSeconds,
        IReadOnlyList<string> HeavyProcessNames,
        ExtractionIntensity ExtractionIntensity,
        int UserIdleMinutes,
        int CpuStartThresholdPercent,
        int CpuPauseThresholdPercent,
        int StartConditionDurationSeconds,
        int PauseConditionDurationSeconds,
        double MinimumAvailableMemoryGb,
        int MaximumMemoryPressurePercent,
        bool DetectHeavyProcesses,
        int ManualRunItemBudget);
    private sealed record LegacySettingsEnvelope(int SchemaVersion, LegacyProductSettings Settings, string ContentHash);
    private sealed record LegacyProductSettings(int SchemaVersion, string DataRoot, bool StartupEnabled,
        ExtractionPolicyMode ExtractionPolicy, int ExtractionBatchSize, int ExtractionPauseSeconds,
        IReadOnlyList<string> HeavyProcessNames);
}

public sealed class ProductGatewayException(string code, string message, Exception? innerException = null) : IOException(message, innerException)
{
    public string Code { get; } = code;
}
