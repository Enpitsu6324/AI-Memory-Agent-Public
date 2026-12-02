using System.Buffers.Binary;
using System.Security;
using AIMemoryAgent.Access;
using Microsoft.Win32;

namespace AIMemoryAgent.Gateway;

public interface IStartupRegistrar
{
    ValueTask<StartupRegistrationView> QueryAsync(CancellationToken cancellationToken = default);
    ValueTask<StartupRegistrationView> ApplyAsync(bool enabled, CancellationToken cancellationToken = default);
}

public sealed class RunStartupRegistrar : IStartupRegistrar
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "AI Memory Agent";
    private readonly string _executable;
    private readonly string _command;
    private readonly bool _canWrite;
    private readonly Func<string?> _readRun;
    private readonly Func<byte[]?> _readApproval;
    private readonly Action<string?> _writeRun;

    internal RunStartupRegistrar(string executable, bool canWrite)
        : this(executable, canWrite, () => ReadValue(RunKey) as string, () => ReadValue(ApprovedKey) as byte[], WriteRun) { }

    internal RunStartupRegistrar(string executable, bool canWrite, Func<string?> readRun, Func<byte[]?> readApproval,
        Action<string?> writeRun)
    {
        _executable = Path.GetFullPath(executable);
        _command = $"\"{_executable}\" --minimized";
        _canWrite = canWrite;
        _readRun = readRun;
        _readApproval = readApproval;
        _writeRun = writeRun;
    }

    public static RunStartupRegistrar ForLaunch(string executable, IEnumerable<string> arguments, string? dataRootOverride)
    {
        var launchArguments = arguments.ToArray();
        if (launchArguments.Contains("--data-root", StringComparer.OrdinalIgnoreCase))
            return new(executable, false, () => null, () => null,
                _ => throw new InvalidOperationException("Login startup is unavailable for an explicit data root."));
        return new(executable, CanWriteForLaunch(launchArguments, dataRootOverride));
    }

    internal static bool CanWriteForLaunch(IEnumerable<string> arguments, string? dataRootOverride) =>
        dataRootOverride is null && arguments.All(argument => argument.Equals("--minimized", StringComparison.OrdinalIgnoreCase));

    public ValueTask<StartupRegistrationView> QueryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(Query());
    }

    public ValueTask<StartupRegistrationView> ApplyAsync(bool enabled, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var state = Query();
        if (!state.CanChange || (enabled ? state.Enabled : !state.Registered)) return ValueTask.FromResult(state);
        if (enabled && (!File.Exists(_executable) || _command.Length > 260))
            throw new ProductGatewayException("STARTUP_EXECUTABLE_INVALID", "程序路径不存在或过长，无法设置登录启动。");

        cancellationToken.ThrowIfCancellationRequested();
        try { _writeRun(enabled ? _command : null); }
        catch (Exception exception) when (exception is IOException or SecurityException or UnauthorizedAccessException)
        {
            throw new ProductGatewayException("STARTUP_REGISTRATION_FAILED", "无法更新当前用户的登录启动项。", exception);
        }
        return ValueTask.FromResult(Query());
    }

    private StartupRegistrationView Query()
    {
        try
        {
            var stored = _readRun();
            var approval = _readApproval();
            if (approval is not null)
            {
                var state = approval.Length >= sizeof(uint) ? BinaryPrimitives.ReadUInt32LittleEndian(approval) : 0;
                if (state is 3 or 7)
                    return new(false, stored is not null, "已被系统禁用", "STARTUP_DISABLED_BY_USER", StartupRegistrationState.DisabledByUser, false);
                if (state is not (2 or 6))
                    return new(false, stored is not null, "无法确认系统登录启动许可", "STARTUP_APPROVAL_UNKNOWN", StartupRegistrationState.Unknown, false);
            }

            var enabled = string.Equals(stored, _command, StringComparison.OrdinalIgnoreCase);
            var explanation = enabled ? "已在登录时自动启动"
                : stored is not null ? "登录启动项指向其他位置" : "未启用开机自动启动";
            if (!_canWrite) explanation += "（当前启动方式仅可查看）";
            return new(enabled, stored is not null, explanation, _canWrite ? null : "STARTUP_CUSTOM_LAUNCH_READ_ONLY",
                enabled ? StartupRegistrationState.Enabled : StartupRegistrationState.Disabled, _canWrite);
        }
        catch (Exception exception) when (exception is IOException or SecurityException or UnauthorizedAccessException)
        {
            return new(false, false, "无法读取登录启动状态", "STARTUP_QUERY_FAILED", StartupRegistrationState.Unknown, false);
        }
    }

    private static object? ReadValue(string path)
    {
        using var key = Registry.CurrentUser.OpenSubKey(path);
        return key?.GetValue(ValueName, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
    }

    private static void WriteRun(string? command)
    {
        if (command is null)
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKey, writable: true);
            key?.DeleteValue(ValueName, throwOnMissingValue: false);
            return;
        }
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        run.SetValue(ValueName, command, RegistryValueKind.String);
    }
}
