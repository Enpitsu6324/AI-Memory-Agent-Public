using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Gateway;

internal sealed class ProductSettingsStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string _path;
    private readonly string _dataRoot;
    private string? _lastWarningZhCn;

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
                if (schema != ProductSettingsDefaults.CurrentSchemaVersion) throw new InvalidDataException();
                var current = JsonSerializer.Deserialize<SettingsEnvelope>(json, Json) ?? throw new InvalidDataException();
                var currentSerialized = JsonSerializer.Serialize(current.Settings, Json);
                if (current.ContentHash != Hash(currentSerialized)) throw new InvalidDataException();
                _lastWarningZhCn = null;
                return Validate(current.Settings);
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
        ProductSettingsDefaults.HeavyProcessNames.ToArray(), ExtractionIntensity.Balanced, 5, 35, 55, 30, 10, 2, 85, true, 250, 5);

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
        Math.Clamp(Math.Min(5, legacy.ExtractionBatchSize), 1, 25));

    private static ExtractionPolicyMode MigratePolicy(ExtractionPolicyMode legacy) =>
        legacy == ExtractionPolicyMode.ManualOnly ? ExtractionPolicyMode.ManualOnly : ExtractionPolicyMode.LightLoad;

    private ProductSettings Validate(ProductSettings settings)
    {
        if (settings.SchemaVersion != ProductSettingsDefaults.CurrentSchemaVersion || Path.GetFullPath(settings.DataRoot) != _dataRoot)
            throw new ProductGatewayException("SETTINGS_DATA_ROOT_INVALID", "数据目录不能在当前窗口中更改。");
        if (settings.ExtractionBatchSize is < 1 or > 100 || settings.ActiveUserBatchSize is < 1 or > 25 || settings.ActiveUserBatchSize > settings.ExtractionBatchSize ||
            settings.ExtractionPauseSeconds is < 5 or > 3600 || settings.ManualRunItemBudget is < 25 or > 100000)
            throw new ProductGatewayException("SETTINGS_RANGE_INVALID", "活跃/空闲批次、手动预算或批次间隔超出允许范围；活跃批次不能大于空闲批次。");
        if (settings.UserIdleMinutes is < 0 or > 240 || settings.CpuStartThresholdPercent is < 1 or > 95 ||
            settings.CpuPauseThresholdPercent is < 2 or > 100 || settings.CpuPauseThresholdPercent <= settings.CpuStartThresholdPercent ||
            settings.StartConditionDurationSeconds is < 0 or > 3600 || settings.PauseConditionDurationSeconds is < 0 or > 3600 ||
            settings.MinimumAvailableMemoryGb is < 0.25 or > 1024 || settings.MaximumMemoryPressurePercent is < 10 or > 99)
            throw new ProductGatewayException("SETTINGS_IDLE_POLICY_INVALID", "系统空闲策略超出允许范围；CPU 暂停阈值必须高于开始阈值。");
        var names = (settings.HeavyProcessNames ?? Array.Empty<string>())
            .Select(name => Path.GetFileNameWithoutExtension(name.Trim()))
            .Where(name => name.Length is > 0 and <= 128)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(64)
            .ToArray();
        return settings with { DataRoot = _dataRoot, HeavyProcessNames = names };
    }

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
