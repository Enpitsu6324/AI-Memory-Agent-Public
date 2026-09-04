using System.Runtime.InteropServices;
using System.Security.Principal;
using AIMemoryAgent.Access;

namespace AIMemoryAgent.Gateway;

internal sealed class WindowsStartupRegistrar(string executablePath, string arguments)
{
    private const string TaskName = "AI Memory Agent";

    public StartupRegistrationView Query()
    {
        if (!OperatingSystem.IsWindows()) return new(false, false, "当前系统不支持 Windows 登录启动", "STARTUP_PLATFORM_UNSUPPORTED");
        try
        {
            dynamic service = Connect();
            dynamic folder = service.GetFolder("\\");
            try
            {
                dynamic task = folder.GetTask(TaskName);
                var enabled = (bool)task.Enabled;
                return new(enabled, true, enabled ? "已在登录时自动启动" : "启动任务已停用", null);
            }
            catch (Exception exception) when (exception is FileNotFoundException || exception is COMException com && (uint)com.HResult == 0x80070002)
            {
                return new(false, false, "未启用开机自动启动", null);
            }
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or FileNotFoundException)
        {
            return new(false, false, "无法读取开机启动状态", "STARTUP_QUERY_FAILED");
        }
    }

    public void Set(bool enabled)
    {
        if (!OperatingSystem.IsWindows()) throw new ProductGatewayException("STARTUP_PLATFORM_UNSUPPORTED", "当前系统不支持 Windows 登录启动。");
        if (enabled && !File.Exists(executablePath))
            throw new ProductGatewayException("AGENT_EXECUTABLE_MISSING_OR_QUARANTINED",
                "后台 Agent 程序文件不存在，可能被安全软件阻止或隔离；未创建登录启动任务。");
        try
        {
            dynamic service = Connect();
            dynamic folder = service.GetFolder("\\");
            if (!enabled)
            {
                try { folder.DeleteTask(TaskName, 0); }
                catch (Exception exception) when (exception is FileNotFoundException || exception is COMException com && (uint)com.HResult == 0x80070002) { }
                return;
            }

            dynamic definition = service.NewTask(0);
            definition.RegistrationInfo.Description = "AI Memory Agent 后台采集、索引与记忆整理";
            definition.Principal.UserId = WindowsIdentity.GetCurrent().Name;
            definition.Principal.LogonType = 3;
            definition.Principal.RunLevel = 0;
            definition.Settings.Enabled = true;
            definition.Settings.Hidden = true;
            definition.Settings.StartWhenAvailable = true;
            definition.Settings.DisallowStartIfOnBatteries = false;
            definition.Settings.StopIfGoingOnBatteries = false;
            definition.Settings.ExecutionTimeLimit = "PT0S";
            definition.Settings.MultipleInstances = 2;
            definition.Settings.RestartCount = 0;
            dynamic trigger = definition.Triggers.Create(9);
            trigger.UserId = WindowsIdentity.GetCurrent().Name;
            dynamic action = definition.Actions.Create(0);
            action.Path = Path.GetFullPath(executablePath);
            action.Arguments = arguments;
            action.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(executablePath));
            folder.RegisterTaskDefinition(TaskName, definition, 6, null, null, 3, null);
        }
        catch (Exception exception) when (exception is COMException or UnauthorizedAccessException or FileNotFoundException)
        {
            throw new ProductGatewayException("STARTUP_REGISTRATION_FAILED", "无法更新开机自动启动。当前用户可能没有任务计划权限。", exception);
        }
    }

    private static dynamic Connect()
    {
        var type = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new PlatformNotSupportedException("Task Scheduler COM service is unavailable.");
        dynamic service = Activator.CreateInstance(type)!;
        service.Connect();
        return service;
    }
}
